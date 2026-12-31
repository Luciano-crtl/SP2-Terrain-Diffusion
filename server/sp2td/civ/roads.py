"""Roads on the ground (stage C5): the 240 m ways of settle.py run again on the survey (the model's 30 m ground, two samples at a time), as
curves with a height, and the bed levelled for them.

Both sides of a region's border find the same crossing: a straight stub square to the border, whose place comes from links.gate and whose
height and slope come from the survey on both sides. Everything else stays so far from the border that it changes no ground there. So a block
only needs the roads of its own region, or, while that has none yet, the stubs its neighbours know.
shape() depends on the place alone: blocks, fine units and their neighbours agree. The water of the generated ground is never filled: the road
runs over it (a bridge) while the ground keeps the river. Large highways, interchanges and roundabouts: junctions.py.
"""
from __future__ import annotations

import struct
from collections import namedtuple

import numpy as np
from scipy import ndimage
from scipy.spatial import cKDTree

from .. import drainage as D, valleys
from ..blocks import BLOCK as SIDE
from ..fastnoise import njit
from ..noise import smoothstep
from . import airfields, farms, junctions, rails, sites, villages

VERSION = 9  # goes up when a rule changes: the roads are laid again and only the ground under them changes

# half: of the pavement, m; grade: wanted at most; steep: where it saves deep cuts (more only where the two ends leave no choice); smooth: m,
# of the curves; bend: radius at least, m
Kind = namedtuple("Kind", "name half grade steep smooth bend")
KINDS = (Kind("local", 2.5, 0.12, 0.16, 60.0, 45.0), Kind("main", 4.0, 0.08, 0.12, 90.0, 80.0),
         Kind("street", 2.5, 0.12, 0.16, 60.0, 45.0),  # of a village (villages.py)
         Kind("avenue", 4.0, 0.12, 0.14, 60.0, 45.0),  # of a city (cityplan.py)
         Kind("farm", 2.2, 0.13, 0.18, 55.0, 40.0),  # a branch into the country (settle.branches)
         Kind("second", 3.0, 0.12, 0.16, 60.0, 45.0),  # a local road from a town to the main ones: asphalt too
         Kind("track", 1.7, 0.14, 0.20, 45.0, 30.0),  # the last branches
         Kind("motorway", 10.5, 0.08, 0.12, 80.0, 170.0),  # what a main road between two large cities is where nobody lives beside it: two and two lanes
         Kind("ramp", 3.0, 0.08, 0.10, 60.0, 45.0),  # one lane of an interchange (junctions.py); it lies on the ground as it is there, or over it
         Kind("ring", 4.5, 0.08, 0.10, 60.0, 15.0),  # a roundabout: it ends where it starts
         Kind("pad", 0.0, 0.08, 0.10, 60.0, 45.0),  # no road: the level ground of an interchange, "half" wide
         Kind("rail", 2.6, 0.02, 0.028, 120.0, 300.0))  # a railway (rails.py): the height is that of the rails
CODE = {k.name: n for n, k in enumerate(KINDS)}
SMALL = (CODE["farm"], CODE["track"])
TUBE, SHUT = 16, (32, 64)  # flags of a kind in the files: in a tunnel; the bed goes on past the road's start, its end, in one: it stops there
LEAD = 45.0  # m a tunnel's tube comes out of the hill at both ends: the ground's samples are 30 m apart
COVER = 9.5  # m of ground over the road from which a tunnel starts
CUTTING = 22.0  # m of a cut that is a tunnel instead
TUNNEL = (1.6, 500.0, 250.0, 3600.0, 0.055)  # the way around: times as long, at least, and m longer; the straight line's length and grade at most
STEP = 20.0  # m between a road's points
STUB = 300.0  # m of straight road at each side of a border (longer in worlds of larger scale; so are the next ones)
SMOOTH_Z = 80.0  # m, of the heights
CUT = 15.0  # m of cut or fill from which a road may be steeper
EXACT = 180.0  # m: how far smoothing reaches
REACH = 120.0  # m from its middle line a road changes ground at most
BANKS = 60.0  # m the banks have for that
STEEPER = 20.0  # m from the bed on, they get steeper than BANK
BANK = 1.5  # 1:1.5
SHOULDER = 1.0
DEEP = 0.25  # m the bed lies under the road's surface: room for what a 30 m ground can't follow
EVEN = 5.5  # m: small roads that cross with less between them are brought to one height; with more, one goes over the other
LANES = 16.0  # m the small roads keep from an interchange's lanes
BALLAST = 0.3  # m more under a railway's: its rails lie on sleepers and stones
KEEP_OFF, OFF = 180.0, 8.0  # m between two roads but where they meet: closer costs OFF times as much, so they meet square
MEET = 700.0  # m around the place where a road should meet another: anywhere there will do
TO_END = 70.0  # m from a road's end: who joins it there joins its end
AIRFIELD = 160.0  # m from an airfield's level ground
ACCESS = 9000.0  # m from an airfield to the road its own one joins, straight
APRON = 65.0  # m its road stays at the apron's height
OVER_WATER = 2.5  # m over a river's 240 m floor
KEEP_RAIL = 400.0  # m: more than a railway keeps a border's height (rails.KEEP_GATE)
LOWEST = 2.5  # m over the sea: low land behind the coast may lie under it
NEXT = 3  # samples along a block's edge in which its water is looked for
BESIDE, DRY = 3.0, 1.0  # m over the water: ground up to BESIDE is not filled within ROOM of it, and none is cut lower than DRY
ROOM = 35.0  # m
RIVERSIDE = 105.0  # m from water in which its level counts; farther off a cut may go below the level painted under dry ground (dry_out)
FILL = 18.0  # m of fill at most; where twice as much would be needed there is none
IN_RIVER, BY_RIVER = 5.0, 1.0  # times the cost of a way in a river's 240 m cell and in those around: it is crossed, not followed

# what is tried for a road: m to each side of its 240 m way; what each metre over 80 % of its grade costs; the smoothing of its curves. The rest only
# where the first leaves deep cuts.
TRIES = ((1500.0, 500.0, 1.0), (1500.0, 2000.0, 0.8), (3000.0, 1000.0, 0.8), (3000.0, 5000.0, 0.8))

DI = np.array([-1, -1, -1, 0, 0, 1, 1, 1, -2, -2, -1, -1, 1, 1, 2, 2], dtype=np.int64)
DJ = np.array([-1, 0, 1, -1, 1, -1, 0, 1, -1, 1, -2, 2, -2, 2, -1, 1], dtype=np.int64)


def larger(spacing: float) -> float:
    """What the lengths above grow by: a coarser ground needs more room."""
    return max(spacing / 30.0, 1.0)


# --- finding the way ---------------------------------------------------------------------------------------------------

@njit(cache=True, nogil=True)
def _run(g, gi, gj, mult, m, grade, steep, start, goal, to, around):
    """The cheapest way over the samples from start (flat index) to a sample of goal, all of them within `around` of `to` (row, column).
    mult: cost of a metre there (0: closed). Parents (-1: none) and the goal reached, or -1."""
    h, w = g.shape
    dist = np.full(h * w, np.inf)
    par = np.full(h * w, -1, np.int64)
    done = np.zeros(h * w, np.bool_)
    cap = 1024
    K = np.empty(cap)
    I = np.empty(cap, np.int64)
    dist[start] = 0.0
    K[0], I[0], n = 0.0, start, 1
    ti, tj = to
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
        i, j = u // w, u % w
        if goal[i, j]:
            return par, u
        for d in range(16):
            a, b = i + DI[d], j + DJ[d]
            if a < 0 or b < 0 or a >= h or b >= w or mult[a, b] <= 0.0:
                continue
            v = a * w + b
            if done[v]:
                continue
            L = np.sqrt(float(DI[d] ** 2 + DJ[d] ** 2))
            if d >= 8 and mult[(i + a) // 2, (j + b) // 2] <= 0.0:
                continue
            s = abs(g[a, b] - g[i, j]) / (L * m)
            across = abs(0.5 * (gi[i, j] + gi[a, b]) * DJ[d] - 0.5 * (gj[i, j] + gj[a, b]) * DI[d]) / L
            c = 1.0 + 80.0 * s * s + 14.0 * across * across
            if s > 0.8 * grade:
                c += steep * (s - 0.8 * grade)
            nd = dist[u] + c * L * 0.5 * (mult[i, j] + mult[a, b])
            if nd < dist[v]:
                dist[v] = nd
                par[v] = u
                if n >= cap:
                    K = np.concatenate((K, np.empty(cap)))
                    I = np.concatenate((I, np.empty(cap, np.int64)))
                    cap *= 2
                key = nd + max(np.sqrt((a - ti) ** 2 + (b - tj) ** 2) - around, 0.0)  # the multipliers are 1 or more
                c = n
                while c > 0:
                    p = (c - 1) >> 1
                    if K[p] <= key:
                        break
                    K[c], I[c] = K[p], I[p]
                    c = p
                K[c], I[c] = key, v
                n += 1
    return par, -1


def _resample(p: np.ndarray, step: float) -> np.ndarray:
    """Points every `step` m (a little less) along a line, its ends kept."""
    keep = np.r_[True, np.hypot(*np.diff(p, axis=0).T) > 1e-6]
    p = p[keep]
    if len(p) < 2:
        return p
    s = np.r_[0.0, np.cumsum(np.hypot(*np.diff(p, axis=0).T))]
    n = max(int(np.ceil(s[-1] / step)), 1)
    t = np.linspace(0.0, s[-1], n + 1)
    return np.stack([np.interp(t, s, p[:, k]) for k in (0, 1)], 1)


def _blur(a: np.ndarray, sigma: float, reach: int) -> np.ndarray:
    """Smoothed along axis 0; mirrored through the ends, so they stay and a straight end stays straight."""
    n = len(a)
    r = min(reach, n - 1)
    if r < 1:
        return a.copy()
    k = np.exp(-0.5 * (np.arange(-r, r + 1) / sigma) ** 2)
    k /= k.sum()
    a2 = a.reshape(n, -1)
    big = np.concatenate([2.0 * a2[:1] - a2[r:0:-1], a2, 2.0 * a2[-1:] - a2[-2:-r - 2:-1]])
    return np.stack([np.convolve(big[:, c], k, mode="valid") for c in range(big.shape[1])], 1).reshape(a.shape)


def _bends(p: np.ndarray, radius: float, keep: float) -> np.ndarray:
    """The line with its tight bends widened to about `radius`; the first and last `keep` m stay."""
    for k in range(80):
        step = p[1:] - p[:-1]
        ds = np.hypot(*step.T)
        s = np.r_[0.0, np.cumsum(ds)]
        turn = np.abs(np.arctan2(step[:-1, 0] * step[1:, 1] - step[:-1, 1] * step[1:, 0], (step[:-1] * step[1:]).sum(1)))
        turn = np.convolve(np.r_[0.0, turn, 0.0], np.full(3, 1.0 / 3.0), mode="same")
        bad = (turn * radius > ds.mean()) & (s > keep) & (s < s[-1] - keep)
        if not bad.any():
            break
        soft = _blur(np.minimum(ndimage.maximum_filter1d(bad.astype(np.float64), 5), 1.0), 2.0, 6)
        soft = np.where((s > keep) & (s < s[-1] - keep), np.clip(soft, 0.0, 1.0), 0.0)
        p = _resample(p + soft[:, None] * (_blur(p, 2.0, 6) - p), STEP)
        if len(p) < 6:
            break
    return p


@njit(cache=True, nogil=True)
def _graded(g, steps):
    """Between the highest line under g and the lowest over it that climb no more than steps[k] from point k to the next."""
    n = len(g)
    low, high = g.copy(), g.copy()
    for k in range(1, n):
        low[k] = min(low[k], low[k - 1] + steps[k - 1])
        high[k] = max(high[k], high[k - 1] - steps[k - 1])
    for k in range(n - 2, -1, -1):
        low[k] = min(low[k], low[k + 1] + steps[k])
        high[k] = max(high[k], high[k + 1] - steps[k])
    return 0.5 * (low + high)


class Laying:
    """The roads of one region being laid. ground: the survey with one more tile all around (final m)."""

    def __init__(self, layout, u: int, v: int, plan: dict, civil: dict, fields: list, ground: np.ndarray, around: int, waters=None):
        self.spacing, self.u, self.v = layout.spacing, u, v
        self.big = larger(layout.spacing)
        self.m = 2.0 * layout.spacing
        self.around = around  # samples before the region's first
        self.g = np.ascontiguousarray(ground, dtype=np.float64)
        self.i0, self.j0 = (D.region_start(k) * D.CELL + 0.5 - 2.0 * around for k in (u, v))  # native px of g[0, 0]
        self.plain = self.g.astype(np.float32)  # of which both sides of a border know the same
        n = len(ground) - 2 * around
        # The valleys the blocks cut for their rivers, up to a kilometre from the plan's cells and some hundred metres deep.
        self.waters = waters  # villages.Waters
        wet = waters.whole() if waters is not None else None
        self.dug = wet is not None
        if self.dug:
            self.g[around:around + n, around:around + n] += np.minimum(wet[1], 0.0)
        else:
            self._banks(plan, layout.s.vertical_exaggeration)
        self.g = np.ascontiguousarray(airfields.shape(fields, self.g.astype(np.float32), self.i0, self.j0, 2.0, layout.spacing), dtype=np.float64)
        self.fields = fields
        gz, gx = np.gradient(ndimage.uniform_filter(self.g, 3), self.m)
        self.gi, self.gj = np.ascontiguousarray(gz), np.ascontiguousarray(gx)
        r = n // D.N
        up = lambda a: np.repeat(np.repeat(a, r, 0), r, 1)
        lake = np.isfinite(plan["level"]) & (plan["kind"] > 0)
        sea = plan["sea"]
        river = ~sea & ~lake & (plan["q"] >= D.Q_MIN)
        self.river = river
        if self.dug:
            self.floor = np.where(np.isfinite(wet[0]), wet[0].astype(np.float64) + OVER_WATER, -np.inf)  # what a road must stay over
            mult = np.where(np.isfinite(wet[0]), IN_RIVER, 1.0)
            mult[wet[2]] = 0.0
        else:
            self.floor = np.where(river, np.minimum(plan["level"], plan["ground"] + 5.0).astype(np.float64) * layout.s.vertical_exaggeration + OVER_WATER,
                                  -np.inf)
            mult = np.where(up(river), IN_RIVER, 1.0)
            mult[up(ndimage.binary_dilation(river, np.ones((3, 3))) & ~river)] = BY_RIVER
        inner = self.g[around:around + n, around:around + n]
        mult[up(lake | sea) | (up(ndimage.binary_dilation(sea, iterations=2)) & (inner < 1.0))] = 0.0
        rows = -(self.i0 + 2.0 * (around + np.arange(n))) * self.spacing
        cols = (self.j0 + 2.0 * (around + np.arange(n))) * self.spacing
        for f in fields:
            s, c = airfields._frame(f)
            x0, z0, x1, z1 = airfields.bounds(f)
            a, b = np.nonzero((rows >= z0) & (rows <= z1))[0], np.nonzero((cols >= x0) & (cols <= x1))[0]
            if not len(a) or not len(b):
                continue
            part = np.s_[a[0]:a[-1] + 1, b[0]:b[-1] + 1]
            dx, dz = cols[part[1]][None, :] - f["x"], rows[part[0]][:, None] - f["z"]
            p, q = dx * s + dz * c, dx * c - dz * s
            for u0, u1, v0, v1 in f["rects"]:
                near = np.hypot(p - np.clip(p, u0, u1), q - np.clip(q, v0, v1)) < AIRFIELD * self.big
                mult[part][near] = 0.0
        rim = int(np.ceil(1.6 * REACH * self.big / self.m))
        mult[:rim], mult[-rim:], mult[:, :rim], mult[:, -rim:] = 0.0, 0.0, 0.0, 0.0
        self.mult = np.ascontiguousarray(mult)
        self.n = n
        self.roads: list = []
        self.held: tuple = [], np.empty((4096, 4)), [0]  # of _points()
        self.tubes: list = []  # tunnels: nothing meets them
        self.pads: list = []  # level ground of the interchanges
        self.seed, self.plan, self.river_size = layout.seed, plan, layout.s.river_size
        self.vertical = layout.s.vertical_exaggeration
        self.info = {"straight": 0, "steep": 0, "km": 0.0, "cut": 0.0}
        self.cells: set = set()
        self.civil = civil
        self.wet = None  # villages.water_of
        self.lifts: list = []  # (x, z, reach, height): a line being laid stays over it there
        self.ties: list = []  # the same: the height it should have
        self.rail_stubs: list = []
        self.wish = None  # of a line being laid (rails.py), for each of its points: the height it should have, the least, the ground with its rivers
        self.flooded = np.zeros((n, n), dtype=bool)  # by the dams' lakes

    def _banks(self, plan, vertical):
        """Raises the survey (the ground before the rivers) where a river's plan stands over it: its hollow gets filled. How deep the blocks cut
        their rivers in is not known here: they choose the course on their own ground, and a road over a deep one is a high bridge."""
        river = ~plan["sea"] & (plan["kind"] == 0) & (plan["q"] >= D.Q_MIN)
        if not river.any():
            return
        a, n = self.around, len(self.g) - 2 * self.around
        r = n // D.N
        far, (y, x) = ndimage.distance_transform_edt(~np.repeat(np.repeat(river, r, 0), r, 1), return_indices=True)
        part = self.g[a:a + n, a:a + n]
        level = (np.minimum(plan["level"], plan["ground"] + 5.0).astype(np.float64) * vertical)[y // r, x // r] + 1.0
        near = (far * self.m < 60.0 * self.big) & (level > part)
        part[near] = level[near]

    # places are (x, z) m; samples (row, column) of the region

    def sample(self, x, z):
        return (-z / self.spacing - self.i0) / 2.0 - self.around, (x / self.spacing - self.j0) / 2.0 - self.around

    def place(self, i, j):
        return (self.j0 + 2.0 * (np.asarray(j) + self.around)) * self.spacing, -(self.i0 + 2.0 * (np.asarray(i) + self.around)) * self.spacing

    def height(self, p, of=None):
        i, j = self.sample(p[:, 0], p[:, 1])
        return ndimage.map_coordinates(self.g if of is None else of, [i + self.around, j + self.around], order=1, mode="nearest")

    def middle(self, cell):
        k = D.CELL * self.spacing
        return np.array([(cell[1] + 0.5) * k, -(cell[0] + 0.5) * k])

    def stub(self, key, c):
        return crossing(key, c, self.spacing, lambda p: self.height(p, self.plain).astype(np.float64))

    def _end(self, cell, gates):
        """Where a road starts: (place, fixed line inwards or None, the road joined and the point of it, or None)."""
        if tuple(cell) in gates and tuple(cell) not in self.cells:
            s = gates[tuple(cell)]
            inwards = s["in"] if s["u"] == (self.u, self.v) else -s["in"]
            far = s["at"] + inwards * STUB * self.big
            return far, (s, inwards), None
        p = self.middle(cell)
        if tuple(cell) in self.cells and self.roads:
            q, first = self._points()
            open_ = np.array([r["kind"] for r in self.roads]) < CODE["motorway"]
            at, far = _closest(q, first, open_, float(p[0]), float(p[1]), 1.3 * STUB * self.big / self.m, float(self.n - 1))
            if far < 1500.0 * self.big:
                k = int(np.searchsorted(first, at, side="right")) - 1
                return q[at, :2].copy(), None, (k, at - int(first[k]))
        return p, None, None

    def _points(self):
        """The points of all roads one after the other (x, z, their samples), and where each road's begin (and the end). Kept: roads come one by one."""
        known, q, first = self.held
        ways = [r["p"] for r in self.roads]
        if len(known) > len(ways) or any(a is not b for a, b in zip(known, ways)):
            known, first = [], [0]
        more = ways[len(known):]
        end = first[-1] + sum(len(p) for p in more)
        if end > len(q):
            q = np.concatenate([q[:first[-1]], np.empty((2 * end - first[-1], 4))])
        for p in more:
            a, b = first[-1], first[-1] + len(p)
            q[a:b, :2] = p[:, :2]
            q[a:b, 2], q[a:b, 3] = self.sample(p[:, 0], p[:, 1])
            first.append(b)
        self.held = ways, q, first
        return q[:end], np.array(first)

    def _route(self, cells, a, b, meet, near, steep):
        """The way between two places near the cells, as places. meet: the road it ends at (anywhere near b), or None."""
        near *= self.big
        c = (np.asarray(cells) - (D.region_start(self.u), D.region_start(self.v))) * (self.n // D.N) + (self.n // D.N - 1) / 2.0
        ends = [np.array([float(k) for k in self.sample(*q)]) for q in (a, b)]
        pad = int(near / self.m) + 3
        lo = np.maximum(np.floor(np.minimum(c.min(0), np.minimum(*ends))).astype(int) - pad, 0)
        hi = np.minimum(np.ceil(np.maximum(c.max(0), np.maximum(*ends))).astype(int) + pad + 1, self.n)
        box = np.s_[lo[0]:hi[0], lo[1]:hi[1]]
        line = _resample(np.concatenate([ends[0][None], c, ends[1][None]]), 0.7)
        away = np.ones(hi - lo, dtype=bool)
        k = np.clip(np.rint(line).astype(int) - lo, 0, hi - lo - 1)
        away[k[:, 0], k[:, 1]] = False
        away = ndimage.distance_transform_edt(away) * self.m
        mult = np.where(away <= near, self.mult[box], 0.0)
        if self.roads:
            other = np.ones(hi - lo, dtype=bool)
            _strike(other, self._points()[0], int(lo[0]), int(lo[1]))
            mult[ndimage.distance_transform_edt(other) * self.m < KEEP_OFF * self.big] *= OFF
        around = np.s_[self.around + lo[0]:self.around + hi[0], self.around + lo[1]:self.around + hi[1]]
        w = mult.shape[1]
        flat = []
        for e in ends:
            i, j = (int(t) for t in np.clip(np.rint(e).astype(int) - lo, 0, np.array(mult.shape) - 1))
            if mult[i, j] <= 0.0:  # on the nearest open sample
                open_ = mult > 0.0
                if not open_.any():
                    return None
                near_, (ii, jj) = ndimage.distance_transform_edt(~open_, return_indices=True)
                if near_[i, j] * self.m > 400.0 * self.big:
                    return None
                i, j = int(ii[i, j]), int(jj[i, j])
            flat.append(i * w + j)
        goal = np.zeros(mult.shape, dtype=np.bool_)
        spread = 0.0
        goal[flat[1] // w, flat[1] % w] = True
        if meet is not None:
            q = self.roads[meet]["p"]
            i, j = self.sample(q[:, 0], q[:, 1])
            ok = (np.hypot(*(q[:, :2] - b).T) < MEET * self.big) & (np.minimum(np.minimum(i, j), self.n - 1 - np.maximum(i, j)) * self.m > 1.3 * STUB * self.big)
            i, j = np.rint(i[ok]).astype(int) - lo[0], np.rint(j[ok]).astype(int) - lo[1]
            ok = (i >= 0) & (j >= 0) & (i < goal.shape[0]) & (j < goal.shape[1])
            goal[i[ok], j[ok]] = True
            spread = MEET * self.big / self.m + 2.0
        if goal[flat[0] // w, flat[0] % w]:
            return np.array([a, b])
        par, end = _run(np.ascontiguousarray(self.g[around]), np.ascontiguousarray(self.gi[around]), np.ascontiguousarray(self.gj[around]),
                        np.ascontiguousarray(mult), self.m, self.grade, steep, flat[0], goal, (float(flat[1] // w), float(flat[1] % w)), spread)
        if end < 0:
            return None
        way = [end]
        while way[-1] != flat[0]:
            way.append(int(par[way[-1]]))
        way = np.array(way[::-1])
        x, z = self.place(way // w + lo[0], way % w + lo[1])
        way = np.stack([x, z], 1)
        if meet is not None:  # on the other road's line
            q = self.roads[meet]["p"]
            at = int(np.argmin(np.hypot(*(q[:, :2] - way[-1]).T)))
            last = int(TO_END * self.big / STEP)  # points: no stump of the other road beyond the meeting
            tied = self.roads[meet].get("tied", (False, False))  # it goes on there as another kind of road
            if at <= last:
                at = min(last, len(q) // 2) if tied[0] else 0
            elif at >= len(q) - 1 - last:
                at = max(len(q) - 1 - last, len(q) // 2) if tied[1] else -1
            b = q[at, :2]
        return np.concatenate([[a], way[1:-1], [b]])

    def _heights(self, p, ends, kind, tubes=()):
        """The road's height along its points. tubes: (first point, last point, height at both) of each tunnel."""
        n = len(p)
        ds = float(np.hypot(*(p[1:] - p[:-1]).T).mean())
        s = np.arange(n) * ds
        g = self.height(p)
        i, j = self.sample(p[:, 0], p[:, 1])
        k = self.n // len(self.floor)
        ci, cj = (np.clip((np.rint(q) / k).astype(int), 0, len(self.floor) - 1) for q in (i, j))
        floor = self.floor[ci, cj]
        for x, z, reach, level in self.ties:
            g[np.hypot(p[:, 0] - x, p[:, 1] - z) < reach] = level
        for x, z, reach, level in self.lifts:
            near = np.hypot(p[:, 0] - x, p[:, 1] - z) < reach
            floor[near] = np.maximum(floor[near], level)
        g = np.maximum(np.maximum(g, floor), LOWEST)
        for a, b, ya, yb in tubes:
            floor[a:b + 1] = -np.inf
            g[a:b + 1] = np.linspace(ya, yb, b - a + 1)
        g = _blur(g, 60.0 / ds, int(120.0 / ds) + 1)
        if self.wish is not None and len(self.wish) == n:
            g = np.maximum(self.wish[:, 0], LOWEST)
            floor = np.maximum(floor, self.wish[:, 1])
            for x, z, reach, level in self.ties:
                g[np.hypot(p[:, 0] - x, p[:, 1] - z) < reach] = level
        fixed = np.full(n, np.nan)
        joins = []
        for back, (place, line, meet) in ((False, ends[0]), (True, ends[1])):
            order = slice(None, None, -1) if back else slice(None)
            along = s
            if line is not None:
                k = along <= line[0].get("keep", STUB * self.big) + (140.0 if kind == CODE["rail"] else 1.0)  # smoothing takes some of it
                y = line[0]["height"] + line[0]["slope"] * along * (1.0 if line[1] is line[0]["in"] or np.array_equal(line[1], line[0]["in"]) else -1.0)
                f = fixed[order]
                f[k] = y[k]
                if "keep" in line[0]:
                    joins.append((order, np.maximum(along - line[0]["keep"] + 40.0 * self.big, 0.0), y + 0.02))
            elif meet is not None:
                r = self.roads[meet[0]]
                q = p[order]
                d, y = _nearest(q[:, 0].copy(), q[:, 1].copy(), r["p"])
                k = np.cumprod((d <= 40.0 * self.big) & (along <= 200.0 * self.big)).astype(bool)
                f = fixed[order]
                f[k] = y[k]
                joins.append((order, d, y))
        grade = KINDS[kind].grade
        at = np.nonzero(np.isfinite(fixed))[0]
        head = at[at < n // 2].max() if (at < n // 2).any() else None
        tail = at[at >= n // 2].min() if (at >= n // 2).any() else None
        if head is not None and tail is not None and tail > head:
            need = abs(fixed[tail] - fixed[head]) / ((tail - head) * ds)
            grade = max(grade, 1.1 * need)
        steps = np.full(n - 1, grade * ds)
        most = max(grade, KINDS[kind].steep) * ds
        for again in range(4):
            y = _graded(g, steps)
            for e in (head, tail):
                if e is not None:
                    up = np.r_[0.0, np.cumsum(steps)]
                    cone = np.abs(up - up[e])
                    y = np.clip(y, fixed[e] - cone, fixed[e] + cone)
            deep = ndimage.maximum_filter1d((np.abs(y - g) > CUT).astype(np.uint8), 2 * int(300.0 / ds) + 1) > 0
            if again == 3 or not deep.any():
                break
            steps = np.where(deep[1:] | deep[:-1], np.minimum(steps * 1.2, most), steps)
        y = np.where(np.isfinite(fixed), fixed, y)
        if np.isfinite(floor).any():  # over the rivers: the approaches climb to them
            over = np.where(np.isfinite(floor), floor, -1e9)
            for k in range(1, n):
                over[k] = max(over[k], over[k - 1] - steps[k - 1])
            for k in range(n - 2, -1, -1):
                over[k] = max(over[k], over[k + 1] - steps[k])
            y = np.where(np.isfinite(fixed), y, np.maximum(y, over))
        for a, b, ya, yb in tubes:  # as low as the tunnel needs it, with the slopes that takes on both sides
            k = np.arange(n)
            on = np.interp(k, (a, b), (ya, yb))
            cone = np.maximum(np.maximum(a - k, k - b), 0) * most
            y = np.where(np.isfinite(fixed), y, np.clip(y, on - cone, on + cone))
        y = _blur(y, SMOOTH_Z / ds, int(EXACT * self.big / ds))
        for order, d, level in joins:  # on the other road's bed exactly its height
            if kind == CODE["rail"]:  # no blending: a train would feel the slope of it
                k = int(np.cumprod((d <= 40.0 * self.big + 1.0) & (s <= max(200.0, KEEP_RAIL) * self.big + 1.0)).sum()) - 1
                v = y[order]
                away = float(level[k]) - 0.02 - v[k]
                v[k + 1:] += away * (1.0 - smoothstep(s[k], s[k] + 260.0 * self.big, s[k + 1:]))
                v[:k + 1] = level[:k + 1] - 0.02
                continue
            t = np.clip((d - 40.0 * self.big) / (80.0 * self.big), 0.0, 1.0)
            t = np.where(s <= 400.0 * self.big, t * t * (3.0 - 2.0 * t), 1.0)
            v = y[order]
            v[:] = v * t + (level - 0.02) * (1.0 - t)
        return y

    def _curves(self, way, kind, smooth):
        way = _resample(way, STEP)
        if len(way) < 4:
            return None
        ds = float(np.hypot(*(way[1:] - way[:-1]).T).mean())
        p = _resample(_blur(way, KINDS[kind].smooth * smooth / ds, int(EXACT * self.big / ds)), STEP)
        if len(p) < 4:
            return None
        p = _bends(p, max(KINDS[kind].bend * smooth, KINDS[0].bend) * self.big, (80.0 if kind == CODE["rail"] else EXACT) * self.big)
        return p if len(p) >= 4 else None

    def lay(self) -> dict:
        gates = {}
        r0, c0 = D.region_start(self.u), D.region_start(self.v)
        stubs = []
        dams_ = sites.dams_of(self)
        for axis, a, b, k, c, *wide in self.civil["gates"]:
            s = self.stub((axis, a, b, k), c)
            s["wide"] = bool(wide and wide[0])
            stubs.append(s)
            if axis == "h":
                cell = (r0 + (0 if a == self.u else D.N - 1), c0 + c)
            else:
                cell = (r0 + c, c0 + (0 if b == self.v else D.N - 1))
            gates[cell] = s
        for r in self.civil["roads"]:
            cells = [tuple(c) for c in r["cells"]]
            kind = CODE[r["kind"]]
            curves = CODE["motorway"] if r.get("big") else kind
            self.grade = KINDS[kind].grade
            ends = [self._end(cells[0], gates), self._end(cells[-1], gates)]
            self.cells.update(cells)
            a, b = ends[0][0], ends[1][0]
            back = ends[0][2] is not None and ends[1][2] is None
            if back:  # the meeting place is looked for from the other end
                cells, ends = cells[::-1], ends[::-1]
                a, b = b, a
            best = None
            for near, steep, smooth in TRIES:
                way = self._route(cells, a, b, ends[1][2][0] if ends[1][2] is not None else None, near, steep)
                straight = way is None
                if straight:
                    way = np.concatenate([[a], [self.middle(c) for c in cells[1:-1]], [b]]) if len(cells) > 2 else np.array([a, b])
                if ends[0][1] is not None:
                    way = np.concatenate([[ends[0][1][0]["at"]], way])
                if ends[1][1] is not None:
                    way = np.concatenate([way, [ends[1][1][0]["at"]]])
                p = self._curves(way, curves, smooth)
                if p is None:
                    continue
                for e, back_ in ((0, False), (1, True)):
                    if ends[e][2] is not None:
                        p = self._beside(p, self.roads[ends[e][2][0]]["p"], back_)
                y = self._heights(p, ends, kind)
                ds = float(np.hypot(*(p[1:] - p[:-1]).T).mean())
                deep = np.abs(y - np.maximum(self.height(p), LOWEST))
                rise = np.abs(np.diff(y)) / ds
                bad = float(np.maximum(deep - 1.5 * CUT, 0.0).sum() * ds) + 2e4 * float(np.maximum(rise - 1.3 * KINDS[kind].steep, 0.0).sum())
                score = bad + 0.4 * len(p) * ds
                if best is None or score < best[0]:
                    best = score, p, y, straight, float(deep.max()), float(rise.max(initial=0.0))
                if bad <= 0.0 or straight:
                    break
            if best is None:
                continue
            _, p, y, straight, deep, rise = best
            self.info["straight"] += int(straight)
            self.info["steep"] += int(rise > 1.3 * KINDS[kind].steep)
            self.info["cut"] = max(self.info["cut"], round(deep, 1))
            for part in self._tunnels(p, y, ends, kind, curves):
                part["paved"], part["big"] = bool(r.get("paved")), bool(r.get("big"))
                (self.tubes if part.get("tube") else self.roads).append(part)
                self.info["km"] += float(np.hypot(*np.diff(part["p"][:, :2], axis=0).T).sum()) / 1000.0
        for f in self.fields:
            if not self._access(f):
                self.info["cutOff"] = self.info.get("cutOff", 0) + 1
        built = villages.lay(self, self.plan, self.vertical, _nearest)
        for r in self.roads:
            if r["kind"] == CODE["local"] and r.get("paved"):
                r["kind"] = CODE["second"]
        self.wet = self.wet or villages.water_of(self.plan, self.vertical)
        built += dams_
        lived = [v for v in built if v["tier"] != sites.SITE]
        built += sites.lay(self, built, _nearest)
        junctions.widen(self, lived)
        junctions.build(self, built)
        built += rails.lay(self, built)
        first = len(self.roads)
        self._branches()
        self._even()
        if "rails" in self.info:
            rails.under_branches(self, first)
        estates = farms.lay(self, built)
        return {"u": self.u, "v": self.v, "roads": self.roads + self.tubes + self.pads, "villages": built, "farms": estates,
                "stubs": [stub_road(s, self.big) for s in stubs + self.rail_stubs], "info": self.info}

    def _tunnels(self, p, y, ends, kind, curves):
        """The road as the parts it is laid in: straight through the hills it would go far around."""
        ds = float(np.hypot(*np.diff(p, axis=0).T).mean())
        lead = LEAD * self.big
        tubes = []  # (first, last point under COVER, the height at both)
        for _ in range(6 if kind != CODE["rail"] else 0):  # those know where they want one
            found = self._shortcut(p, y, tubes, ds, 1.0 if kind != CODE["local"] else 1.35)
            done = None
            for _, a, b in found[:6]:
                way = self._curves(np.concatenate([p[:a + 1], p[b:]]), curves, 1.0)
                if way is None:
                    continue
                step = float(np.hypot(*np.diff(way, axis=0).T).mean())
                near = lambda q: int(np.argmin(np.hypot(*(way - q).T)))
                old = [(near(p[i]), near(p[j]), yi, yj) for i, j, yi, yj in tubes]
                ground = self._carved(way, near(p[a]), near(p[b]))
                high = _under(way, ground, near(p[a]), near(p[b]), y[a], y[b])
                if high is None or any(i <= high[1] and j >= high[0] for i, j, *_ in old):
                    continue
                high = sorted(old + [high])
                new = self._heights(way, ends, kind, high)
                if any((ground - new)[i:j + 1].min() < 0.75 * COVER for i, j, *_ in high) or (np.abs(np.diff(new)) / step).max() > 1.3 * KINDS[kind].steep:
                    continue
                cuts = np.maximum(new - np.maximum(self.height(way), LOWEST), 0.0)
                if cuts.max() > 1.5 * FILL and cuts.max() > 1.2 * (y - self.height(p)).max():
                    continue
                done = way, new, high, step
                break
            if done is None:
                break
            self.info["tunnels"] = self.info.get("tunnels", 0) + 1
            self.info["saved"] = round(self.info.get("saved", 0.0) + (len(p) * ds - len(done[0]) * done[3]) / 1000.0, 1)
            p, y, tubes, ds = done
        # Where it lies deep in the ground as it is.
        deep = self.height(p) - y
        if kind == CODE["rail"]:
            line = np.column_stack([p, y])
            over = [(c[0], float(r["p"][c[2], 2] - y[c[0]])) for r in self.roads if r["kind"] != kind for c in rails._cross(line, r["p"])]
            tubes = rails.bores(self.wish[:, 2] - y, y, ds, self.big, [c for c in over if c[1] > 3.0])
            self.info["tunnels"] = self.info.get("tunnels", 0) + len(tubes)
            deep = np.zeros(len(p))
        label, count = ndimage.label(deep > COVER)
        room = int((lead + 60.0 * self.big) / ds) + 1
        for k in range(1, count + 1):
            w = np.nonzero(label == k)[0]
            a, b = int(w[0]), int(w[-1])
            if deep[w].max() < CUTTING or (b - a) * ds < 100.0 or a < room or b > len(p) - 1 - room or any(a <= t[1] + 2 * room and b >= t[0] - 2 * room for t in tubes):
                continue
            if (self._carved(p, a, b) - y)[a:b + 1].min() < 0.75 * COVER:
                continue
            tubes = sorted(tubes + [(a, b, float(y[a]), float(y[b]))])
            self.info["tunnels"] = self.info.get("tunnels", 0) + 1
        q = np.ascontiguousarray(np.column_stack([p, y]))
        if not tubes:
            return [{"kind": kind, "p": q}]
        s = np.arange(len(p)) * ds
        cut = lambda a, b: np.ascontiguousarray(np.column_stack([np.interp(t, s, q[:, k]) for t in (np.linspace(a, b, max(int(np.ceil((b - a) / STEP)), 1) + 1),) for k in range(3)]))
        out, at, shut = [], 0.0, False
        for i, j, *_ in tubes:
            a, b = s[i] - lead, s[j] + lead
            out.append({"kind": kind, "p": cut(at, a), "tied": (shut, True), "shut": (shut, True)})
            tube = cut(a, b)
            out.append({"kind": kind, "p": tube, "tube": True})
            self.info["tubeKm"] = round(self.info.get("tubeKm", 0.0) + (b - a) / 1000.0, 2)
            at, shut = b, True
            self._close(tube, 60.0)  # nothing else starts or ends beside it
        out.append({"kind": kind, "p": cut(at, s[-1]), "tied": (True, False), "shut": (True, False)})
        return out

    def _carved(self, p, a, b):
        """The ground at the points of a line; from a to b with the valleys the blocks dig into it for their rivers."""
        g = np.array(self.height(p))
        if self.waters is not None and not self.dug:
            g[a:b + 1] += np.minimum(self.waters.around(p[a:b + 1, 0], p[a:b + 1, 1])[1], 0.0)
        return g

    def _close(self, p, reach):
        """No road from here on within reach (m) of these points."""
        w = int(np.ceil(reach * self.big / self.m))
        for r, c in zip(*(np.rint(k).astype(int) for k in self.sample(p[:, 0], p[:, 1]))):
            self.mult[max(r - w, 0):r + w + 1, max(c - w, 0):c + w + 1] = 0.0

    def _shortcut(self, p, y, tubes, ds, harder):
        """Where a straight tunnel saves the most: [(m saved, first point, last point)], the best first."""
        factor, least, short, long, grade = TUNNEL
        n, big = len(p), self.big
        room = int((LEAD * big + 160.0) / ds) + 1  # to the road's ends and to other tunnels
        s = np.arange(n) * ds
        free = np.ones(n, dtype=bool)
        free[:room], free[n - room:] = False, False
        for i, j, *_ in tubes:
            free[max(i - room, 0):j + room + 1] = False
        found = []
        for a in np.nonzero(free)[0][::2]:
            b = np.arange(a + 12, min(n, a + int(4.0 * long * big / ds)), 2)
            b = b[free[b]]
            stop = [t[0] for t in tubes if t[0] > a]
            if stop:
                b = b[b < min(stop)]
            d = np.hypot(p[b, 0] - p[a, 0], p[b, 1] - p[a, 1])
            save = s[b] - s[a] - factor * harder * d
            ok = (d > short * big) & (d < long * big) & (save > least * harder * big) & (np.abs(y[b] - y[a]) < grade * d)
            found += [(float(k), int(a), int(t)) for k, t in zip(save[ok], b[ok])]
        found.sort(key=lambda t: (-t[0], t[1], t[2]))
        out = []
        for k, a, b in found[:4000]:
            if any(abs(a - i) + abs(b - j) < 12 for _, i, j in out):
                continue
            d = float(np.hypot(*(p[b] - p[a])))
            t = np.linspace(0.0, 1.0, int(d / 30.0) + 2)[:, None]
            line = p[a] + t * (p[b] - p[a])
            deep = self.height(line) - (y[a] + t[:, 0] * (y[b] - y[a])) > COVER
            if deep.mean() < 0.55 or (self.height(line) - (y[a] + t[:, 0] * (y[b] - y[a]))).min() < -10.0:
                continue
            i = np.nonzero(deep)[0]
            if not deep[i[0]:i[-1] + 1].all():
                continue
            r, c = (np.clip(np.rint(k).astype(int), 0, self.n - 1) for k in self.sample(line[:, 0], line[:, 1]))
            e = self.n // len(self.floor)
            if (self.mult[r, c] <= 0.0).any() or np.isfinite(self.floor[r // e, c // e][i[0]:i[-1] + 1]).any():
                continue
            out.append((k, a, b))
            if len(out) >= 6:
                break
        return out

    def _branches(self):
        """The small roads of settle.branches(): each ends at a road that is there already. None crosses a highway or its lanes."""
        for r in self.roads:
            if CODE["motorway"] <= r["kind"] <= CODE["ring"]:
                self._close(r["p"], 95.0)
        lanes = [r["p"][:, :2] for r in self.roads if r["kind"] == CODE["ramp"]]
        lanes = cKDTree(np.concatenate(lanes)) if lanes else None
        km = {"farm": self._ruled([r["line"] for r in self.civil.get("branches") or () if "line" in r]), "track": 0.0}
        lost = 0
        for r in self.civil.get("branches") or ():
            if "line" in r:
                continue
            cells, kind = [tuple(c) for c in r["cells"]], CODE[r["kind"]]
            a = self.middle(cells[0])
            end, _, meet = self._end(cells[-1], {})
            p = None
            if meet is not None:
                self.grade = KINDS[kind].grade
                for near, steep, smooth in TRIES[:2]:
                    way = self._route(cells, a, end, meet[0], min(near, 700.0), steep)
                    p = None if way is None else self._curves(way, kind, smooth)
                    if p is not None:
                        break
            if p is None:
                lost += 1
                continue
            p = self._beside(p, self.roads[meet[0]]["p"], True)
            if lanes is not None and lanes.query(p[:, :2], distance_upper_bound=LANES * self.big)[0].min() < np.inf:  # its road ends in an interchange
                lost += 1
                continue
            y = self._heights(p, [(p[0], None, None), (p[-1], None, meet)], kind)
            self.roads.append({"kind": kind, "p": np.ascontiguousarray(np.column_stack([p, y]))})
            self.cells.update(cells)
            km[r["kind"]] += float(np.hypot(*np.diff(p, axis=0).T).sum()) / 1000.0
        self.info["branchKm"], self.info["trackKm"], self.info["branchesLost"] = round(km["farm"], 1), round(km["track"], 1), lost

    def _even(self) -> None:
        """Small roads that cross each other do so at one height: the lesser one's, or the later one's, is raised or lowered on both sides. One that crosses
        another just before its end, ends there."""
        from .rails import _along, _cross
        small = [n for n, r in enumerate(self.roads) if r["kind"] < CODE["motorway"]]
        if not small:
            return
        lo, hi = (np.array([f(self.roads[n]["p"][:, :2], 0) for n in small]) for f in (np.min, np.max))
        rank = {CODE[k]: n for n, k in enumerate(("main", "second", "local", "avenue", "street", "farm", "track"))}

        def brought(p, q, k, t, e, u) -> np.ndarray | None:  # p at q's height where they cross; None: it is
            s = _along(p)
            at = s[k] + t * (s[k + 1] - s[k])
            d = q[e, 2] + u * (q[e + 1, 2] - q[e, 2]) - p[k, 2] - t * (p[k + 1, 2] - p[k, 2])
            if abs(d) >= EVEN:
                return None
            reach = max(abs(d) / 0.05, 60.0 * self.big)
            before, after = (1.0 - smoothstep(12.0, 12.0 + max(min(reach, room - 14.0), 1.0), np.abs(s - at)) for room in (at, s[-1] - at))
            x = p[k] + t * (p[k + 1] - p[k]) + (0.0, 0.0, d)
            if min(at, s[-1] - at) >= 30.0:  # both ends stay as they are
                return None if abs(d) < 0.05 else np.column_stack([p[:, :2], p[:, 2] + d * np.where(s <= at, before, after)])
            if (abs(d) < 0.05 and min(at, s[-1] - at) < 1.0) or s[-1] < 90.0:
                return None
            w = np.column_stack([p[:, :2], p[:, 2] + d * (after if at < s[-1] - at else before)])
            return np.concatenate([x[None], w[s > at + 1.0]]) if at < s[-1] - at else np.concatenate([w[s < at - 1.0], x[None]])

        def ends(n, k, t) -> bool:
            s = _along(self.roads[n]["p"])
            at = s[k] + t * (s[k + 1] - s[k])
            return min(at, s[-1] - at) < 30.0

        for again in range(4):
            moved = False
            for b, n in enumerate(small):
                for a in np.nonzero(((lo[:b] <= hi[b]) & (hi[:b] >= lo[b])).all(1))[0]:
                    m = small[a]
                    for k, t, e, u in _cross(self.roads[n]["p"], self.roads[m]["p"]):
                        i, j = (n, (k, t)), (m, (e, u))
                        first, second = ends(n, k, t), ends(m, e, u)
                        if second and not first or first == second and rank[self.roads[n]["kind"]] < rank[self.roads[m]["kind"]]:  # the first of the two gives way
                            i, j = j, i
                        p = brought(self.roads[i[0]]["p"], self.roads[j[0]]["p"], *i[1], *j[1])
                        if p is not None:
                            self.roads[i[0]]["p"] = np.ascontiguousarray(p)
                            moved = True
                            break  # what else they cross at: the next time
            if not moved:
                break

    def _ruled(self, lines) -> float:
        """The straight roads of the plains (x, z of both ends): each goes from one road it crosses to the next, and what cannot be reached is left out. Returns km."""
        if not lines:
            return 0.0
        kind, first = CODE["farm"], len(self.roads)
        self.grade = KINDS[kind].grade
        streets = [r["p"][:, :2] for r in self.roads if r["kind"] in (CODE["street"], CODE["avenue"])]
        streets = np.concatenate(streets) if streets else np.zeros((0, 2))
        joined = []  # the roads each of them meets
        for x0, z0, x1, z1 in lines:
            a, b = np.array([x0, z0]), np.array([x1, z1])
            long = float(np.hypot(*(b - a)))
            t = (b - a) / long
            side = np.array([t[1], -t[0]])
            cuts, close = [], np.zeros(int(long / STEP) + 1, dtype=bool)
            for k, r in enumerate(self.roads):
                q = r["p"][:, :2] - a
                u, v = q @ t, q @ side
                near = (np.abs(v) < 60.0) & (u > -60.0) & (u < long + 60.0)
                if not near.any():
                    continue
                if k < first:
                    close[np.clip((u[near] / STEP).astype(int), 0, len(close) - 1)] = True
                w = np.nonzero((v[:-1] <= 0.0) != (v[1:] <= 0.0))[0]
                at = u[w] + (u[w + 1] - u[w]) * v[w] / (v[w] - v[w + 1])
                cuts += [(float(s), k) for s in at if -1.0 <= s <= long + 1.0]
                for e in (0, -1):  # it ends on this one
                    if abs(v[e]) < 1.0 and -1.0 <= u[e] <= long + 1.0:
                        cuts.append((float(u[e]), k))
            cuts.sort()
            stops = [(0.0, None)] + [c for n, c in enumerate(cuts) if not n or c[0] - cuts[n - 1][0] > 5.0] + [(long, None)]
            if len(stops) > 2 and stops[1][0] < 5.0:
                stops = stops[1:]
            if len(stops) > 2 and stops[-2][0] > long - 5.0:
                stops = stops[:-1]
            for (s0, k0), (s1, k1) in zip(stops[:-1], stops[1:]):
                if s1 - s0 < 260.0 or any(k is not None and self.roads[k]["kind"] >= CODE["motorway"] for k in (k0, k1)):
                    continue
                s = np.linspace(s0, s1, max(int(round((s1 - s0) / STEP)), 4) + 1)
                p = a + s[:, None] * t
                inner = (s > s0 + 160.0) & (s < s1 - 160.0)
                i, j = (np.clip(np.rint(q).astype(int), 0, self.n - 1) for q in self.sample(p[:, 0], p[:, 1]))
                if (self.mult[i, j][inner] <= 0.0).any() or close[np.clip((s[inner] / STEP).astype(int), 0, len(close) - 1)].any():
                    continue
                if len(streets) and np.hypot(streets[:, 0, None] - p[None, ::3, 0], streets[:, 1, None] - p[None, ::3, 1]).min() < 110.0:
                    continue
                p = np.ascontiguousarray(p)
                y = self._heights(p, [(p[0], None, None if k0 is None else (k0, 0)), (p[-1], None, None if k1 is None else (k1, 0))], kind)
                if np.abs(np.diff(y)).max() / (s[1] - s[0]) > 1.3 * KINDS[kind].steep or np.abs(y - np.maximum(self.height(p), LOWEST)).max() > 14.0:
                    continue
                self.roads.append({"kind": kind, "p": np.ascontiguousarray(np.column_stack([p, y])), "ruled": True})
                joined.append([k for k in (k0, k1) if k is not None])
        # Which of them lead to the rest of the roads.
        reached = set(range(first))
        while True:
            more = {first + n for n, ks in enumerate(joined) if first + n not in reached and any(k in reached for k in ks)}
            more |= {k for n, ks in enumerate(joined) if first + n in reached for k in ks if k not in reached}
            if not more:
                break
            reached |= more
        self.roads[first:] = [r for n, r in enumerate(self.roads[first:]) if first + n in reached]
        for r in self.roads[first:]:
            p = r["p"][::3]
            self.cells.update(zip(np.floor(-p[:, 1] / (D.CELL * self.spacing)).astype(int).tolist(), np.floor(p[:, 0] / (D.CELL * self.spacing)).astype(int).tolist()))
        return float(sum(np.hypot(*np.diff(r["p"][:, :2], axis=0).T).sum() for r in self.roads[first:])) / 1000.0

    def _beside(self, p, other, back):
        """p without the part before its end (back: its last point, else the first) that runs along the road it meets: it ends where the two part."""
        q = p[::-1] if back else p
        d, _ = _nearest(q[:, 0].copy(), q[:, 1].copy(), np.ascontiguousarray(other))
        k = int(1500.0 * self.big / STEP)
        near = np.nonzero(d[:k] < 25.0)[0]
        last = int(near[-1]) if len(near) else 0
        if last * STEP < 100.0 or len(q) - last < 6:
            return p
        at = other[int(np.argmin(np.hypot(other[:, 0] - q[last + 1, 0], other[:, 1] - q[last + 1, 1]))), :2]
        q = _resample(np.concatenate([at[None], q[last + 2:]]), STEP)
        return np.ascontiguousarray(q[::-1] if back else q)

    def _access(self, f) -> bool:
        """The road from an airfield's apron to the nearest road that can be reached."""
        s, c = airfields._frame(f)
        outwards = np.array([c, -s]) * f["side"]
        a = np.array([f["x"], f["z"]]) + (f["half"] + f["apron"][1] - 1.0) * outwards
        return self.spur(a, outwards, float(f["height"]), int(bool(f["paved"])), AIRFIELD * self.big + 3.0 * self.m)

    def spur(self, a, outwards, height: float, kind: int, free: float, reach: float = ACCESS, keep: float = APRON) -> bool:
        """A road from the edge of level ground (place a, at `height`; closed to roads for `free` m beyond) to the nearest road that can be reached."""
        self.grade = KINDS[kind].grade
        gate = a + outwards * (airfields.GROW * self.spacing + free)
        near = []
        for k, r in enumerate(self.roads):
            if r["kind"] >= CODE["ramp"]:
                continue
            q = r["p"]
            i, j = self.sample(q[:, 0], q[:, 1])
            d = np.hypot(q[:, 0] - gate[0], q[:, 1] - gate[1])
            d = np.where(np.minimum(np.minimum(i, j), self.n - 1 - np.maximum(i, j)) * self.m < 1.4 * STUB * self.big, np.inf, d)
            at = int(np.argmin(d))
            if d[at] < reach * self.big:
                near.append((float(d[at]), k, at))
        cell = lambda p: (int(np.floor(-p[1] / (D.CELL * self.spacing))), int(np.floor(p[0] / (D.CELL * self.spacing))))
        for far, k, at in sorted(near)[:4]:
            b = self.roads[k]["p"][at, :2].copy()
            way = self._route([cell(gate), cell(b)], gate, b, k, max(1500.0, 0.5 * far / self.big), TRIES[0][1])
            if way is None:
                continue
            p = self._curves(np.concatenate([[a], way]), kind, 1.0)
            if p is None:
                continue
            line = {"height": height, "slope": 0.0, "in": outwards, "keep": keep * self.big}
            y = self._heights(p, [(a, (line, outwards), None), (b, None, (k, at))], kind)
            self.roads.append({"kind": kind, "p": np.column_stack([p, y])})
            self.info["km"] += float(np.hypot(*np.diff(p, axis=0).T).sum()) / 1000.0
            return True
        return False


def _under(p, g, a, b, ya, yb):
    """The points of a road's line between a and b that lie COVER m under the ground g, on the straight slope from height ya to yb: (first, last,
    their heights), or None where they are not all in one."""
    if b - a < 6:
        return None
    deep = g[a:b + 1] - np.linspace(ya, yb, b - a + 1) > COVER
    i = np.nonzero(deep)[0]
    if len(i) < 6 or not deep[i[0]:i[-1] + 1].all():
        return None
    at = lambda k: float(ya + (yb - ya) * k / (b - a))
    return a + int(i[0]), a + int(i[-1]), at(i[0]), at(i[-1])


def crossing(key, c: int, spacing: float, height) -> dict:
    """The stub of a border's crossing: at (x, z), "in": the unit step into the region the key names, its height there and slope that way."""
    axis, a, b, _ = key
    line = D.region_start(a if axis == "h" else b) * D.CELL
    other = (D.region_start(b if axis == "h" else a) + c) * D.CELL + 4.0
    if axis == "h":
        at, step = np.array([other, -line]) * spacing, np.array([0.0, -1.0])
    else:
        at, step = np.array([line, -other]) * spacing, np.array([1.0, 0.0])
    t = np.arange(-10, 11) * 0.1 * STUB * larger(spacing)
    g = height(at + t[:, None] * step)
    slope = float(np.clip((t * (g - g.mean())).sum() / (t * t).sum(), -0.07, 0.07))
    # from numbers both sides have: millimetres
    return {"at": at, "in": step, "u": (a, b), "height": round(float(g.mean()), 2), "slope": round(slope, 4)}


def stub_road(s: dict, big: float) -> dict:
    t = np.array([-1.0, 0.0, 1.0]) * STUB * big
    return {"kind": CODE["rail" if s.get("rail") else "motorway" if s.get("wide") else "main"], "p": np.column_stack([s["at"] + t[:, None] * s["in"], s["height"] + s["slope"] * t])}


@njit(cache=True, nogil=True)
def _closest(q, first, open_, x, z, rim, last):
    """The point of the open roads nearest to (x, z) and how far it is; none less than rim samples from the border."""
    best, at = np.inf, 0
    for r in range(len(open_)):
        if open_[r]:
            for k in range(first[r], first[r + 1]):
                d = (q[k, 0] - x) ** 2 + (q[k, 1] - z) ** 2
                if d < best and min(q[k, 2], q[k, 3], last - q[k, 2], last - q[k, 3]) >= rim:
                    best, at = d, k
    return at, np.sqrt(best)


@njit(cache=True, nogil=True)
def _strike(open_, q, i0, j0):
    """Closes the samples the points lie on."""
    for k in range(len(q)):
        i, j = int(np.rint(q[k, 2])) - i0, int(np.rint(q[k, 3])) - j0
        if 0 <= i < open_.shape[0] and 0 <= j < open_.shape[1]:
            open_[i, j] = False


@njit(cache=True, nogil=True)
def _nearest(x, z, p):
    """Distance to a road's middle line and its height there."""
    d, y = np.full(len(x), np.inf), np.zeros(len(x))
    for k in range(len(p) - 1):
        ax, az, ay = p[k]
        bx, bz, by = p[k + 1]
        ux, uz = bx - ax, bz - az
        q = ux * ux + uz * uz
        if q <= 0.0:
            continue
        for i in range(len(x)):
            t = min(max(((x[i] - ax) * ux + (z[i] - az) * uz) / q, 0.0), 1.0)
            e = np.hypot(x[i] - ax - t * ux, z[i] - az - t * uz)
            if e < d[i]:
                d[i], y[i] = e, ay + t * (by - ay)
    return d, y


def needed(civil: dict) -> bool:
    return bool(civil["roads"] or civil["gates"] or civil.get("branches") or civil.get("farms") or civil.get("sites") or any(p["tier"] in villages.TIERS for p in civil["settlements"]))


def surveyed(plans, civil: dict, u: int, v: int) -> list:
    """The ground tiles region (u, v)'s roads still need the survey of."""
    return sorted(k for k in tiles(civil, u, v) if not plans.has_survey(*k))


def survey(plans, u: int, v: int, vertical: float, need: set | None = None):
    """The survey of region (u, v) and one tile around it; (ground, samples before the region). Tiles outside `need` may be missing."""
    t = airfields.tiles(u), airfields.tiles(v)
    rows, side = [], None
    for a in range(t[0].start - 1, t[0].stop + 1):
        row = []
        for b in range(t[1].start - 1, t[1].stop + 1):
            s = plans.survey(a, b) if need is None or (a, b) in need or (a in t[0] and b in t[1]) else None
            if s is not None:
                side = len(s)
            elif need is None or (a, b) in need or (a in t[0] and b in t[1]):
                return None, 0
            row.append(s)
        rows.append(row)
    empty = np.zeros((side, side), np.float32)
    return np.concatenate([np.concatenate([empty if s is None else s for s in row], axis=1) for row in rows]) * np.float32(vertical), side


def tiles(civil: dict, u: int, v: int) -> set:
    """The survey's tiles that region (u, v)'s roads need: its own, and across the border beside its crossings."""
    if not needed(civil):
        return set()
    n = D.N // D.GROUND
    out = {(a, b) for a in airfields.tiles(u) for b in airfields.tiles(v)}
    for axis, a, b, _, c, *_ in civil["gates"]:
        for k in {(c - 2) // D.GROUND, (c + 2) // D.GROUND}:
            k = min(max(k, 0), n - 1)
            for side in (-1, 0):
                out.add((n * a + side, n * b + k) if axis == "h" else (n * a + k, n * b + side))
    return out


def plan(layout, plans, civil: dict, fields: list, u: int, v: int) -> dict:
    if not needed(civil):
        return {"u": u, "v": v, "roads": [], "stubs": [], "villages": [], "farms": [], "info": {"straight": 0, "steep": 0, "km": 0.0, "cut": 0.0}}
    ground, around = survey(plans, u, v, layout.s.vertical_exaggeration, tiles(civil, u, v))
    if ground is None:
        raise RuntimeError(f"roads of region ({u},{v}): its survey is missing")
    laying = Laying(layout, u, v, plans.region(u, v), civil, fields, ground, around, villages.Waters(layout, plans, u, v, ground, around))
    return laying.lay()


# --- the ground --------------------------------------------------------------------------------------------------------

@njit(cache=True, nogil=True)
def _near(p, half, i0, j0, step, spacing, reach, far, lev, turn, shut0, shut1):
    """Where this road is nearer than those before: far (m from the edge of its bed), lev (its height there), turn (how a cell lies to it).
    shut0, shut1: nothing past its start, its end."""
    n, w = far.shape
    m = step * spacing
    x0, z1 = j0 * spacing, -i0 * spacing
    any_ = False
    for k in range(len(p) - 1):
        ax, az, ay = p[k]
        bx, bz, by = p[k + 1]
        ux, uz = bx - ax, bz - az
        q = ux * ux + uz * uz
        if q <= 0.0:
            continue
        a, b = max(int(np.floor((z1 - max(az, bz) - reach) / m)), 0), min(int(np.ceil((z1 - min(az, bz) + reach) / m)), n - 1)
        c, d = max(int(np.floor((min(ax, bx) - reach - x0) / m)), 0), min(int(np.ceil((max(ax, bx) + reach - x0) / m)), w - 1)
        for i in range(a, b + 1):
            z = -(i0 + i * step) * spacing
            for j in range(c, d + 1):
                x = (j0 + j * step) * spacing
                t = ((x - ax) * ux + (z - az) * uz) / q
                if (shut0 and k == 0 and t < 0.0) or (shut1 and k == len(p) - 2 and t > 1.0):
                    continue
                t = min(max(t, 0.0), 1.0)
                ex, ez = x - ax - t * ux, z - az - t * uz
                e = np.sqrt(ex * ex + ez * ez)
                if e <= reach and e - half < far[i, j]:
                    far[i, j], lev[i, j] = e - half, ay + t * (by - ay)
                    turn[i, j] = (abs(ex) + abs(ez)) / e if e > 1e-3 else 1.0
                    any_ = True
    return any_


@njit(cache=True, nogil=True)
def _bed(h, level, near, far, lev, turn, m, banks, steeper, bank):
    changed = False
    before = h.copy()
    room = max(int(ROOM / m + 0.5), 1)
    for i in range(h.shape[0]):
        for j in range(h.shape[1]):
            if far[i, j] == np.inf:
                continue
            old, water, painted = float(h[i, j]), max(float(level[i, j]), 0.0), level[i, j] > 0.0
            if old <= water:
                continue
            if not near[i, j]:
                water, painted = 0.0, False
            out = far[i, j] - m * turn[i, j]  # every corner of a cell the pavement touches lies on the bed
            new = lev[i, j]
            if out > 0.0:
                over = (out - steeper) / (banks - steeper)
                if over >= 1.0:
                    continue
                most = out / bank / (1.0 - max(over, 0.0))
                new = min(max(old, new - most), new + most)
            rows, columns = i == 0 or i == h.shape[0] - 1, j == 0 or j == h.shape[1] - 1
            if rows or columns:
                # On its edge the next block must come to the same: they agree on the water, but not on the levels painted under the banks.
                water, painted = 0.0, False
                reach = 0 if rows and columns else NEXT
                for k in range(-reach, reach + 1):
                    for a, b in ((i, j + k), (i + k, j)):
                        if (a == i and not rows and k != 0) or (b == j and not columns and k != 0):
                            continue
                        if 0 <= a < h.shape[0] and 0 <= b < h.shape[1] and before[a, b] < level[a, b] and level[a, b] > water:
                            water, painted = float(level[a, b]), True
            if new > old and lev[i, j] > old + FILL:  # over deep ground the road is a bridge: the fill ends in a slope
                new = old + (new - old) * max(2.0 - (lev[i, j] - old) / FILL, 0.0)
            new = max(new, min(old, water + DRY))
            if new > old and painted and old < water + BESIDE:
                # The levels go on far under the ground beside a river: only water that is really near keeps its banks.
                wet = rows or columns
                if not wet:
                    for a in range(max(i - room, 0), min(i + room + 1, h.shape[0])):
                        for b in range(max(j - room, 0), min(j + room + 1, h.shape[1])):
                            if before[a, b] < level[a, b]:
                                wet = True
                if wet:
                    continue
            new = np.float32(new)
            if new != h[i, j]:
                h[i, j] = new
                changed = True
    return changed


def beds(roads: list, big: float):
    """The roads that have a bed of their own, and of a tunnel the two ends outside the hill."""
    for r in roads:
        if r.get("tube"):
            p = r["p"]
            s = np.r_[0.0, np.cumsum(np.hypot(*np.diff(p[:, :2], axis=0).T))]
            at = lambda t: np.column_stack([np.interp(t, s, p[:, k]) for k in range(3)])
            lead = min(LEAD * big, 0.4 * s[-1])
            yield {"kind": r["kind"], "p": np.ascontiguousarray(at(np.linspace(0.0, lead, 4))), "shut": (True, True)}
            yield {"kind": r["kind"], "p": np.ascontiguousarray(at(np.linspace(s[-1] - lead, s[-1], 4))), "shut": (True, True)}
        elif r["kind"] != CODE["ramp"]:
            yield r


def shape(roads: list, h: np.ndarray, level: np.ndarray, i0: float, j0: float, step: float, spacing: float) -> np.ndarray:
    """h with the roads' beds: h[a, b] is the height (final m) at native px (i0 + a * step, j0 + b * step), each sample after the road nearest to
    it. level: of the water, which goes on under its banks (0: the sea). h itself when nothing changes."""
    big = larger(spacing)
    reach = REACH * big
    size = (h.shape[0] - 1) * step * spacing
    x0, z1 = j0 * spacing, -i0 * spacing
    far = None
    for r in beds(roads, big):
        p = r["p"]
        half = r.get("half") or KINDS[r["kind"]].half + SHOULDER
        if r["kind"] == CODE["rail"]:
            p = p - (0.0, 0.0, BALLAST)
        a, b = p.min(0) - reach - half, p.max(0) + reach + half
        if b[0] < x0 or a[0] > x0 + size or b[1] < z1 - size or a[1] > z1:
            continue
        if far is None:
            far, lev, turn = np.full(h.shape, np.inf), np.zeros(h.shape), np.zeros(h.shape)
        _near(p, half, float(i0), float(j0), step, spacing, reach + r.get("half", 0.0), far, lev, turn, *r.get("shut", (False, False)))
    if far is None or not np.isfinite(far).any():
        return h
    out = np.array(h, dtype=np.float32)
    near = riverside(h, level, step * spacing, big)
    return out if _bed(out, level, near, far, lev - DEEP, turn, step * spacing, BANKS * big, STEEPER * big, BANK) else h


def riverside(h: np.ndarray, level: np.ndarray, m: float, big: float) -> np.ndarray:
    """The samples (m apart) near enough to water for its level to count."""
    r = int(np.ceil(RIVERSIDE * big / m))
    near = ndimage.maximum_filter1d(ndimage.maximum_filter1d((h < level).astype(np.uint8), 2 * r + 1, axis=0), 2 * r + 1, axis=1) > 0
    # There may be water across the edge: a level that is a river's, not only the one under all dry ground.
    rim = np.ones(h.shape, dtype=bool)
    rim[r:-r, r:-r] = False
    return near | (rim & (level > 0.0) & (level < h - valleys.LAND_MARGIN - 0.2))


def dry_out(before: np.ndarray, after: np.ndarray, levels: np.ndarray | None, low: np.ndarray | None = None) -> np.ndarray | None:
    """The water's levels under ground that was dry and is now cut below them, or nearly: they go down with it. low: the lowest of the new ground
    around each sample. `levels` itself when nothing changes."""
    if levels is None or after is before:
        return levels
    low = after if low is None else low
    cut = (low < levels + 0.9) & (before > levels) & (after < before) & (levels > 0.0)
    if not cut.any():
        return levels
    out = np.array(levels, dtype=np.float32)
    out[cut] = np.maximum(low[cut] - valleys.LAND_MARGIN, 0.0)
    return out


def places(roads: list, spacing: float) -> set:
    """The blocks whose ground the roads may change."""
    out = set()
    for r in roads:
        p = np.concatenate([r["p"][:, :2], 0.5 * (r["p"][1:, :2] + r["p"][:-1, :2])])
        reach = REACH * larger(spacing) + r.get("half", 0.0)
        for dx in (-reach, 0.0, reach):
            for dz in (-reach, 0.0, reach):
                bi, bj = np.floor(((-p[:, 1] - dz) / spacing + SIDE // 2) / SIDE), np.floor(((p[:, 0] + dx) / spacing + SIDE // 2) / SIDE)
                out.update(zip(bi.astype(int).tolist(), bj.astype(int).tolist()))
    return out


# --- files ---------------------------------------------------------------------------------------------------------------

MAGIC = b"SP2R"


def pack(plan_: dict) -> bytes:
    """MAGIC, int32 version, u, v, roads, stubs; per road int32 kind (with TUBE and SHUT), points, float64 x, z of the first and half the width of a pad;
    then float32 x, z (from the first point) and height of each."""
    out = [MAGIC, struct.pack("<5i", VERSION, plan_["u"], plan_["v"], len(plan_["roads"]), len(plan_["stubs"]))]
    for r in plan_["roads"] + plan_["stubs"]:
        p = r["p"]
        shut = r.get("shut", (False, False))
        flags = (TUBE if r.get("tube") else 0) + sum(f for f, on in zip(SHUT, shut) if on)
        out.append(struct.pack("<2i3d", r["kind"] + flags, len(p), p[0, 0], p[0, 1], r.get("half", 0.0)))
        out.append((p - (p[0, 0], p[0, 1], 0.0)).astype("<f4").tobytes())
    return b"".join(out)


def unpack(data: bytes) -> dict:
    version, u, v, n, stubs = struct.unpack_from("<5i", data, 4)
    if data[:4] != MAGIC or version != VERSION:
        raise ValueError("not a file of roads")
    at, roads = 24, []
    for _ in range(n + stubs):
        kind, points, x, z, half = struct.unpack_from("<2i3d", data, at)
        at += 32
        p = np.frombuffer(data, "<f4", 3 * points, at).reshape(-1, 3).astype(np.float64) + (x, z, 0.0)
        at += 12 * points
        r = {"kind": kind % TUBE, "p": np.ascontiguousarray(p)}
        if kind & TUBE:
            r["tube"] = True
        if kind >= SHUT[0]:
            r["shut"] = tuple(bool(kind & f) for f in SHUT)
        if half:
            r["half"] = half
        roads.append(r)
    for r in roads[n:]:
        r["stub"] = True  # part of a road that is in the list too
    return {"u": u, "v": v, "roads": roads[:n], "stubs": roads[n:]}
