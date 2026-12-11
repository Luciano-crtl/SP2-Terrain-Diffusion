"""Rivers on the fine ground (terrainsr.py): the courses a block's 30 m ground has (its r_ file) drawn again as curves, with a bed,
banks and a water level of their own at 7.5 m.

A river of the 30 m ground goes from sample to sample: eight directions, and a bed that is two slopes meeting in a fold. Here
1. `courses`: a block's lines become curves (smoothed along their length) with the bends their width and slope call for. Meanders
   are ~11 widths long on gentle ground and die out towards STEEP. A line keeps its ends on the block's edges, where it runs
   straight across, so two blocks meet without knowing each other; a river that joins another follows it.
   Along its course a river changes (after the river types of Peytavie et al. 2019, "Procedural Riverscapes"): deep, narrower pools
   in the bends, where the water stands level, and wider shallow riffles between them, where it falls; wide rivers on gentle
   ground part around islands.
2. `without_rivers`: the 30 m beds are filled up to the valley floor, so nothing of them is left in the fine ground.
3. `Field`: what the curves make of every sample near them: distance to the water's edge, level, depth, the highest and the lowest
   the ground may be. `Field.carve` applies it: steep bank outside a bend, a flat bar inside it; a low floor, then the valley.
4. `levels`: the water's height for the game every 15 m. Beside a river its level goes on under the banks (PLATEAU), which stand
   above it, so the water always ends where it meets the ground.
Everything is a function of the blocks' files and the place, so units agree on their shared edges.
"""
from __future__ import annotations

import numpy as np
from numba import njit
from scipy import ndimage

from . import valleys as V
from .fastnoise import value_noise

STEP = 4                  # points of a curve per sample of its line
SMOOTH = 3.0              # samples: how far along a line is averaged
BEND_WIDTHS = 11.0        # length of a meander, in widths ...
BEND_SIZE = 2.0           # ... how far it swings to a side, in widths ...
BEND_LEAST, BEND_MOST = 0.6, 2.0  # px: ... at most: in a narrow valley, and where the ground beside it is low ...
BEND_CUT = 2.5            # m: ... that is, no higher than this above the water
STEEP = 0.03              # m/m: no meanders from here on; all of them below a quarter of it
FADE = 4.0                # px: bends die out towards a line's ends, and a river follows the one it joins over this length
BANK = 1.0                # m: the valley floor above the water (as valleys.BANK)
WET = 0.75                # px from the water's edge the level samples still carry the river's level: all those around water
PLATEAU = 1.65            # px from the water's edge: the ground is kept above the level (one level sample beyond WET)
MARGIN = 0.3              # m: the level stays this far under dry ground near water, LAND_MARGIN elsewhere
LEAST_HALF = 0.75         # samples: the least half width, so that a bed is never lost between the samples
REACH = 3.7               # px: how far from its edge a river shapes the ground
RISE = 0.30               # m: lowest ground on the plateau above the water
POOL, RIFFLE = 1.6, 0.5   # depth in the middle of a pool and on a riffle, in mean depths
WIDER = 0.14              # riffles are this much wider than the mean, pools as much narrower
UNEVEN = 0.12             # and so much wider or narrower by chance
FLAT = 0.25               # slope of the water in a pool, in mean slopes (the riffles take the rest)
SCOUR = 0.7               # how much deeper the bed is along the outside of a sharp bend (and shallower inside it)
ISLE_WIDTH = 70.0         # m: rivers have islands from this width on ...
ISLE_SLOPE = 0.006        # m/m: ... up to this slope
ISLE_HALF = (0.15, 0.27)  # half width of an island, in widths of the river
ISLE_LONG = (0.12, 0.30)  # half its length, in places for one (8 widths)
ROUGH = 0.45              # how uneven the bed is, and the outline of the islands
ISLE_LEAST = 11.0         # m: half width of the narrowest (the water's level is known every 15 m)
ISLE_ROOM = 0.55          # the river widens by this much of the width of its islands
ROUGH_SEED = 7            # the beds' noise is a function of the place alone
COLUMNS = 12              # of a curve's points (courses)


def _along(a: np.ndarray, sigma: float) -> np.ndarray:
    """Gaussian mean along the first axis; the ends stay and the direction there is kept (odd reflection)."""
    n = len(a)
    if n < 3:
        return a
    pad = int(4 * sigma) + 1
    b = np.pad(a, ((pad, pad), (0, 0)), mode="reflect", reflect_type="odd")
    out = ndimage.gaussian_filter1d(b, sigma, axis=0, mode="nearest")[pad:pad + n]
    out[0], out[-1] = a[0], a[-1]
    return out


def _room(ground: np.ndarray, at: np.ndarray, normal: np.ndarray, level: np.ndarray, most: float) -> np.ndarray:
    """How far (px) a river may move to the side `normal` before the block's ground stands more than BEND_CUT above it."""
    out = np.full(len(at), BEND_LEAST)
    ok = np.ones(len(at), dtype=bool)
    for d in np.arange(BEND_LEAST + 0.35, most + 1.01, 0.35):  # a px more than it uses: the bank needs room too
        q = at + normal * d
        h = ndimage.map_coordinates(ground, q.T, order=1, mode="nearest")
        ok &= (h < level + BEND_CUT) & (q > 3).all(1) & (q < len(ground) - 4).all(1)
        out[ok] = max(d - 1.0, BEND_LEAST)
    return out


def courses(lines: list[np.ndarray], ground: np.ndarray, i0: int, j0: int, px: float, seed: int, vertical: float = 1.0) -> np.ndarray:
    """The curves of a block (its heights: ground) whose first sample is native pixel (i0, j0): rows (row px, col px, level m, half width m, depth m,
    slope m/m, curvature 1/m (> 0: the bend's centre is on the right hand, rows down), 1 where the next point goes on, then twice:
    half width of an island m (0: none), its middle's place m to the right of the line)."""
    out = []
    moved: dict[tuple[int, int], tuple[np.ndarray, float]] = {}
    for a in lines:
        a = np.asarray(a, np.float64)
        n = len(a)
        if n < 2:
            continue
        t = np.linspace(0, n - 1, (n - 1) * STEP + 1)
        k = np.minimum(t.astype(int), n - 2)
        f = (t - k)[:, None]
        p = a[k] * (1 - f) + a[k + 1] * f
        p[:, 3] = np.maximum(p[:, 3], 1.0)
        s = _along(p, SMOOTH * STEP)
        s[:, 2] = np.minimum.accumulate(s[:, 2])
        seg = np.hypot(*np.diff(s[:, :2], axis=0).T)
        d = np.r_[0.0, np.cumsum(seg)]  # px along the curve
        slope = np.maximum(np.gradient(_along(s[:, 2:3], 6.0 * STEP)[:, 0], d * px) * -1.0, 0.0) / vertical
        room = np.clip(np.minimum(d, d[-1] - d) / FADE, 0.0, 1.0)
        room = room * room * (3 - 2 * room)
        w = s[:, 3]
        wide = np.maximum(w, 9.0)
        gentle = np.clip((STEEP - slope) / (0.75 * STEEP), 0.0, 1.0)
        at = a[0, :2] + (i0, j0)
        own = int(at[0] * 73856093 + at[1] * 19349663) % 100003  # every line its own sequence of bends
        pace = seg * px / (BEND_WIDTHS * 0.5 * (wide[1:] + wide[:-1]))
        n0 = value_noise(np.r_[0.0, np.cumsum(pace)] * 0.3, np.full(len(s), own + 0.5), seed, 910)
        phase = np.r_[0.0, np.cumsum(pace * np.exp(0.45 * n0[1:]))]  # longer and shorter bends
        n1 = value_noise(phase * 0.45, np.full(phase.size, own + 0.5), seed, 911)
        n2 = value_noise(phase * 0.6, np.full(phase.size, own + 0.5), seed, 912)
        swing = np.sin(2 * np.pi * phase + 2.2 * n1) * np.clip(0.6 + 0.9 * n2, 0.1, 1.15)
        q = s[:, :2]
        for _ in range(2):  # the second time the bends lean on a line without the first one's kinks
            tan = np.gradient(q, axis=0)
            tan /= np.maximum(np.hypot(*tan.T), 1e-9)[:, None]
        normal = np.stack([tan[:, 1], -tan[:, 0]], 1) * np.where(swing < 0, -1.0, 1.0)[:, None]
        size = np.minimum(BEND_SIZE * wide / px, BEND_MOST)
        size = np.minimum(size, _room(ground, q, normal, s[:, 2], BEND_MOST)) * gentle
        size = ndimage.gaussian_filter1d(ndimage.minimum_filter1d(size, 2 * STEP + 1, mode="nearest"), STEP, mode="nearest")
        q = q + (size * np.abs(swing) * room)[:, None] * normal
        q = _along(q, 0.35 * STEP)
        end = (int(round(a[-1, 0])), int(round(a[-1, 1])))
        if end in moved:  # joins a river that is drawn already
            g = np.clip(1.0 - (d[-1] - d) / FADE, 0.0, 1.0)
            g = g * g * (3 - 2 * g)
            q = q + g[:, None] * (moved[end][0] - q[-1])
        pool = np.abs(np.sin(2 * np.pi * phase + 2.2 * n1))  # 1 in the bends, 0 where the river changes sides
        z = _steps(s[:, 2], d, w / px, pool, room)
        if end in moved:
            z = np.minimum.accumulate(z + g * (moved[end][1] - z[-1]))
        for m in range(n):
            moved.setdefault((int(round(a[m, 0])), int(round(a[m, 1]))), (q[m * STEP], float(z[m * STEP])))
        t1 = np.gradient(q * px, axis=0)
        t2 = np.gradient(t1, axis=0)
        bend = (t1[:, 0] * t2[:, 1] - t1[:, 1] * t2[:, 0]) / np.maximum(np.hypot(*t1.T) ** 3, 1e-6)
        bend = _along(bend[:, None], 0.5 * STEP)[:, 0]
        depth = V.depth_m((w / 7.2) ** 2) * vertical * (1.0 + room * (RIFFLE + (POOL - RIFFLE) * pool ** 1.5 - 1.0))
        n3 = value_noise(phase * 1.7, np.full(phase.size, own + 0.5), seed, 913)
        isles = _islands(w, slope, phase, room, own, seed)
        half = w / 2 * (1.0 + room * (WIDER * (1.0 - 2.0 * pool) + UNEVEN * n3)) + ISLE_ROOM * (isles[0] + isles[2])
        on = np.ones(len(q))
        on[-1] = 0.0
        out.append(np.column_stack([q + (i0, j0), z, half, depth, slope, bend, on, *isles]))
    return np.concatenate(out) if out else np.zeros((0, COLUMNS))


def _steps(level: np.ndarray, d: np.ndarray, width: np.ndarray, pool: np.ndarray, room: np.ndarray) -> np.ndarray:
    """The water's level along a river (d, width: px) that falls little in the pools and more on the riffles between them, as much
    as before over every bend. Ends stay; it never rises."""
    drop = np.maximum(-np.diff(level), 0.0)
    if drop.sum() <= 0.0:
        return level
    g = FLAT + (1.0 - FLAT) * 3.0 * (1.0 - pool) ** 2
    g = 1.0 + room * (g - 1.0)
    g = 0.5 * (g[1:] + g[:-1])
    step = np.maximum(np.diff(d), 1e-6)
    sigma = max(0.5 * BEND_WIDTHS * float(np.median(np.maximum(width, 9.0 / 30.0))) / float(step.mean()), 1.0)
    mean = lambda a: ndimage.gaussian_filter1d(a, sigma, mode="nearest")
    new = g * step * mean(drop) / np.maximum(mean(g * step), 1e-9)
    z = np.concatenate([[0.0], np.cumsum(new)])
    z = level[0] - z * (level[0] - level[-1]) / max(z[-1], 1e-9)
    # no farther from the level it had than the ground beside it allows
    z = level + np.clip(z - level, -1.0, 1.0) * np.minimum(1.0, 4.0 * room)
    z[0], z[-1] = level[0], level[-1]
    return np.minimum.accumulate(z)


def _islands(w, slope, phase, room, own, seed):
    """Two rows of islands along a river: half width (m, 0 where there is none) and place across (m, + to the right) of each."""
    out = []
    fits = np.clip((w - 0.85 * ISLE_WIDTH) / (0.3 * ISLE_WIDTH), 0.0, 1.0) * np.clip((ISLE_SLOPE - slope) / (0.4 * ISLE_SLOPE), 0.0, 1.0)
    fits = fits * np.clip(2.5 * room - 1.0, 0.0, 1.0)
    for row, (salt, side) in enumerate(((920, -1.0), (930, 1.0))):
        t = phase * 1.35 + 0.5 * row + 3.1 * row * row  # an island at most every 8 widths, the rows out of step
        k = np.floor(t)
        u = t - k
        there = value_noise(k * 7.3 + 0.5, np.full(k.size, own + 0.5), seed, salt)
        long = ISLE_LONG[0] + (ISLE_LONG[1] - ISLE_LONG[0]) * (0.5 + 0.5 * value_noise(k * 5.1 + 0.5, np.full(k.size, own + 0.5), seed, salt + 1))
        at = 0.5 + 0.18 * value_noise(k * 6.7 + 0.5, np.full(k.size, own + 0.5), seed, salt + 4)
        size = ISLE_HALF[0] + (ISLE_HALF[1] - ISLE_HALF[0]) * (0.5 + 0.5 * value_noise(k * 3.7 + 0.5, np.full(k.size, own + 0.5), seed, salt + 2))
        y = (u - at) / long  # blunt upstream, with a longer tail
        x = np.clip(1.0 - np.where(y < 0.0, 1.5 * y, 0.8 * y) ** 2, 0.0, 1.0) ** 0.7
        wide = w >= 2.0 * ISLE_WIDTH
        b = size * np.where(wide, 0.8, 1.0) * w * x * fits * (there > (-0.25 if row == 0 else 0.05))
        if row:
            b = b * wide  # narrower rivers have one row
        b = np.where(b >= ISLE_LEAST * 0.5, b, 0.0)
        across = value_noise(k * 2.3 + 0.5, np.full(k.size, own + 0.5), seed, salt + 3)
        off = np.where(wide, side * (0.17 + 0.13 * across), 0.14 * across)
        out += [b, off * w]
    return out


def lines_near(p: np.ndarray, i0: float, j0: float, size: float, margin: float = 16.0) -> list[np.ndarray]:
    """The curves (courses) in and near the square of `size` px at native pixel (i0, j0), as valleys.pack_lines takes them: rows (row
    px, col px from that corner, level m, width m), downstream."""
    out = []
    if not len(p):
        return out
    near = np.all((p[:, :2] > (i0 - margin, j0 - margin)) & (p[:, :2] < (i0 + size + margin, j0 + size + margin)), axis=1)
    near |= np.r_[near[1:] & (p[:-1, 7] > 0), False] | np.r_[False, near[:-1] & (p[:-1, 7] > 0)]  # a point beyond on each side
    start = None
    for k in range(len(p)):
        if near[k] and start is None:
            start = k
        if start is not None and (not near[k] or p[k, 7] == 0.0 or k + 1 == len(p)):
            stop = k + 1 if near[k] else k
            if stop - start >= 2:
                out.append(np.column_stack([p[start:stop, 0] - i0, p[start:stop, 1] - j0, p[start:stop, 2], 2.0 * p[start:stop, 3]]))
            start = None
    return out


def straight(lines: list[np.ndarray], i0: int, j0: int) -> np.ndarray:
    """The lines as the 30 m ground has them, in the same form."""
    out = [np.column_stack([a[:, 0] + i0, a[:, 1] + j0, a[:, 2], a[:, 3] / 2, np.zeros((len(a), 3)), np.r_[np.ones(len(a) - 1), 0.0],
                            np.zeros((len(a), COLUMNS - 8))])
           for a in (np.asarray(x, np.float64) for x in lines) if len(a) >= 2]
    return np.concatenate(out) if out else np.zeros((0, COLUMNS))


@njit(cache=True, nogil=True, inline="always")
def _bank(e, slope, turn, v):
    """The highest ground e m from the water's edge, above the water. turn: -1 outside of a bend .. 1 inside it."""
    g = min(max((slope - 0.004) / 0.04, 0.0), 1.0)  # 0 plain .. 1 mountain
    m = (0.22 + 0.35 * g) * np.exp(-1.2 * turn)
    top = v * (BANK - 0.35 * max(turn, 0.0) * (1.0 - g))
    z = m * e
    if z > top:
        o = e - top / m
        floor = 26.0 - 20.0 * g
        z = top + 0.02 * min(o, floor)
        if o > floor:
            o -= floor
            z += (0.35 + 0.45 * g) * o + 0.004 * o * o
    return z


@njit(cache=True, nogil=True)
def _field(p, i0, j0, step, n, px, v, least, dist, near, cap, low, line):
    """dist: m to the nearest water's edge (< 0 in the water); near: level, half, depth, slope there; cap, low: the highest and
    lowest ground; line: at the nearest place of a river's line, in half widths from it, then how far (half widths, + on the
    outside of the bend times its sharpness), the distance into an island (m, < 0: in the water beside it) and the depth in the
    middle of the river there. step: samples per px."""
    for s in range(p.shape[0] - 1):
        if p[s, 7] == 0.0:
            continue
        ai, aj = (p[s, 0] - i0) * step, (p[s, 1] - j0) * step
        di, dj = (p[s + 1, 0] - i0) * step - ai, (p[s + 1, 1] - j0) * step - aj
        l2 = max(di * di + dj * dj, 1e-12)
        m = px / step  # m per sample
        most = max(max(p[s, 3], p[s + 1, 3]), least * m)
        r = int(most / m + REACH * step) + 1
        lo_i, hi_i = max(int(np.floor(min(ai, ai + di))) - r, 0), min(int(np.ceil(max(ai, ai + di))) + r + 1, n)
        lo_j, hi_j = max(int(np.floor(min(aj, aj + dj))) - r, 0), min(int(np.ceil(max(aj, aj + dj))) + r + 1, n)
        for i in range(lo_i, hi_i):
            for j in range(lo_j, hi_j):
                f = min(max(((i - ai) * di + (j - aj) * dj) / l2, 0.0), 1.0)
                oi, oj = i - ai - f * di, j - aj - f * dj
                d = np.sqrt(oi * oi + oj * oj) * m
                half = max(p[s, 3] + (p[s + 1, 3] - p[s, 3]) * f, least * m)
                e = d - half
                if e > REACH * px:
                    continue
                level = p[s, 2] + (p[s + 1, 2] - p[s, 2]) * f
                slope = p[s, 5]
                if e < 0.0 and d / half < line[i, j, 0]:
                    line[i, j, 0] = d / half
                    line[i, j, 3] = p[s, 4] + (p[s + 1, 4] - p[s, 4]) * f
                    side = 1.0 if di * oj - dj * oi > 0.0 else -1.0
                    line[i, j, 1] = -min(max(side * p[s, 6] * half * 6.0, -1.0), 1.0) * d / half
                    into = -1e9
                    for c0 in (8, 10):
                        b = p[s, c0] + (p[s + 1, c0] - p[s, c0]) * f
                        if b > 0.0:
                            into = max(into, b - abs(side * d - (p[s, c0 + 1] + (p[s + 1, c0 + 1] - p[s, c0 + 1]) * f)))
                    line[i, j, 2] = into
                if e < dist[i, j]:
                    dist[i, j] = e
                    near[i, j, 0] = level
                    near[i, j, 1] = half
                    near[i, j, 2] = p[s, 4]
                    near[i, j, 3] = slope
                if e > 0.0:
                    side = 1.0 if di * oj - dj * oi > 0.0 else -1.0
                    turn = min(max(side * p[s, 6] * half * 6.0, -1.0), 1.0)
                    c = level + _bank(e, slope, turn, v)
                    if c < cap[i, j]:
                        cap[i, j] = c
                    o = max(e / px - PLATEAU, 0.0)
                    b = level + v * (min(0.05 + 0.05 * e, RISE) - px * (0.15 * o + 0.02 * o * o))
                    if b > low[i, j]:
                        low[i, j] = b


class Field:
    """What the rivers (curves p) do to n x n samples from native pixel (i0, j0), `step` of them per px."""

    def __init__(self, p: np.ndarray, i0: float, j0: float, step: int, n: int, px: float, vertical: float = 1.0):
        self.v, self.px = vertical, px
        self.dist = np.full((n, n), np.inf)
        self.near = np.zeros((n, n, 4))
        self.cap = np.full((n, n), np.inf)
        self.low = np.full((n, n), -np.inf)
        self.shore = self.dist
        self.line = np.empty((n, n, 4))
        self.line[:] = (np.inf, 0.0, -np.inf, 0.0)
        self.rough = np.zeros((n, n))  # -1..1 in the water: the bed's and the islands' unevenness
        if len(p):
            _field(p, float(i0), float(j0), float(step), n, px, vertical, LEAST_HALF, self.dist, self.near, self.cap, self.low, self.line)
            self.shore = self.dist  # without the islands
            wet = self.dist < 0.0
            if wet.any():
                a, b = np.nonzero(wet)
                x, y = (j0 + b / step) * px, (i0 + a / step) * px
                self.rough[wet] = np.clip(0.65 * value_noise(x / 55.0, y / 55.0, ROUGH_SEED, 941) + 0.5 * value_noise(x / 21.0, y / 21.0, ROUGH_SEED, 942), -1, 1)
            into = self.line[..., 2]
            into = np.where(into > -1e6, into + ROUGH * 14.0 * self.rough, into)  # m
            isle = (into > 0.0) & (self.dist < 0.0)
            self.dist = np.where(self.dist < 0.0, np.maximum(self.dist, into), self.dist)
            if isle.any():  # banks of its own, low ones
                level = self.near[..., 0]
                self.cap[isle] = (level + vertical * np.minimum(0.16 * into, 0.9))[isle]
                self.low[isle] = (level + vertical * np.minimum(0.05 + 0.05 * into, RISE))[isle]

    @property
    def reach(self) -> tuple[np.ndarray, np.ndarray]:
        """px to the nearest water's edge and the level there, also beyond what the field holds."""
        near = np.isfinite(self.dist)
        far, (i, j) = ndimage.distance_transform_edt(self.shore > 0.6 * self.px, return_indices=True)
        d = np.where(near, np.maximum(self.shore, 0.0) / self.px, far + np.maximum(self.shore[i, j], 0.0) / self.px)
        return d, np.where(near, self.near[..., 0], self.near[i, j, 0])

    def carve(self, h: np.ndarray, lake: np.ndarray) -> np.ndarray:
        """Ground h with the beds and banks. lake: samples in or right beside a lake or the sea, where no bank is raised."""
        wet = self.dist <= 0.0
        k = 0.25 * self.v  # m: rounds the edge where a bank or the valley's side meets the ground
        with np.errstate(invalid="ignore", over="ignore"):
            x = np.clip(0.5 + 0.5 * (h - self.cap) / k, 0.0, 1.0)
            top = np.where(np.isfinite(self.cap), h + (np.where(np.isfinite(self.cap), self.cap, 0.0) - h) * x - k * x * (1 - x), h)
        out = np.minimum(h, top)
        level, half, depth, slope = np.moveaxis(self.near, 2, 0)
        # The nearest reach's own bank comes first: a lower one farther down a steep river does not cut it.
        own = np.where(self.dist <= PLATEAU * self.px, level + self.v * np.minimum(0.05 + 0.05 * np.maximum(self.dist, 0.0), RISE), -np.inf)
        low = np.minimum(self.low, np.maximum(self.cap, own))
        out = np.where(lake, out, np.maximum(out, low))
        turn = self.line[..., 1]  # the stream digs along the outside of a bend and leaves its sand inside
        depth = np.where(wet, self.line[..., 3], depth) * np.clip(1.0 + SCOUR * turn, 0.35, None) * (1.0 + ROUGH * self.rough)
        side = (0.30 + 0.3 * np.clip(slope / 0.04, 0.0, 1.0)) * np.exp(0.8 * turn)
        bed = level - np.minimum(depth, 0.10 * self.v + side * np.maximum(-self.dist, 0.0))
        return np.where(wet, np.minimum(h, bed), out)


def lakes(ground: np.ndarray, levels: np.ndarray, old: "Field") -> np.ndarray:
    """The samples of the 30 m window in lakes or the sea: water the rivers (old: the field of the straight lines) do not explain,
    and what lies level with it within 3 samples."""
    wet = ground < np.maximum(levels, 0.0)
    core = wet & (old.dist > 0.8 * old.px)
    lv = np.where(wet, np.maximum(levels, 0.0), np.nan)
    for _ in range(3):
        lo = ndimage.grey_dilation(np.where(core, lv, -np.inf), size=3)
        core |= wet & (np.abs(lo - lv) < 0.03)
    return core


def without_rivers(ground: np.ndarray, old: "Field", new: "Field", lake: np.ndarray) -> np.ndarray:
    """The 30 m ground with the beds filled to the valley floor, and the valleys along the new courses (new: their field)."""
    level = old.near[..., 0]
    floor = level + BANK * old.v
    with np.errstate(invalid="ignore"):
        hit = (old.dist < 1.2 * old.px) & ~lake & (ground < floor)
    # Only what the carving of the bed made: lower ground beside a river that runs above it stays.
    hit &= (ground >= level - 13.0 * old.v)
    g = np.where(hit, floor, ground)
    # The sides of a valley cut along the old course have its steps. Evening them out alone would fill the valley's bottom, so a V
    # along the old course (as steep as the sides are on average) goes out first and comes back along the new one. Less and less
    # up to 9 px from the river.
    if not np.isfinite(old.dist).any() or not np.isfinite(new.dist).any():
        return g.astype(np.float32)
    (d0, l0), (d1, l1) = old.reach, new.reach
    x = np.clip((9.0 - np.maximum(d0, d1)) / 4.0, 0.0, 1.0)
    x = np.where(ndimage.binary_dilation(lake, iterations=2), 0.0, x * x * (3 - 2 * x))
    w = np.where((d0 > 0.75) & (d0 < 5.0) & ~lake, 1.0, 1e-6)
    side = np.clip((g - l0 - BANK * old.v) / np.maximum(d0, 0.75), 0.0, 1.5 * old.px)
    side = ndimage.gaussian_filter(w * side, 4.0, mode="nearest") / ndimage.gaussian_filter(w, 4.0, mode="nearest")
    v0, v1 = (side * np.minimum(d, 12.0) for d in (d0, d1))
    out = g + x * (ndimage.gaussian_filter(g - v0, 1.2, mode="nearest") + v1 - g)
    return np.maximum(out, np.minimum(g, l1 + BANK * old.v)).astype(np.float32)  # never down under the new river's own bank


def levels(low: np.ndarray, field: "Field", lake_level: np.ndarray, inland: np.ndarray) -> np.ndarray | None:
    """The water levels (m) every 15 m (half a px). low: the lowest ground around each sample, up to the next ones, and the ground
    there (2, n, n); field: the rivers at these samples; lake_level: level of the lake in reach of a sample (NaN: none); inland:
    ground the sea does not reach. None: the plain sea level everywhere.

    The game draws the level as straight surfaces between the samples. So every sample of a square with water in it has the water's
    own level, and all others lie under all the ground around them: no water shows where there is none."""
    around, h = low
    lake = np.where(np.isfinite(lake_level), lake_level, -np.inf)
    sea = (h < 0.0) & ~inland
    lake = np.where(sea, 0.0, np.where(h < lake, lake, -np.inf))
    ring = ndimage.grey_dilation(lake, size=3)
    water = np.where(np.isfinite(lake) | (h >= ring), np.maximum(lake, ring), -np.inf)
    river = field.dist <= WET * field.px
    if not river.any() and not (water != 0.0)[np.isfinite(water)].any() and not (inland & (h < 0.0)).any():
        return None
    water = np.where(river & ~((field.dist > 0.0) & np.isfinite(lake)), field.near[..., 0], water)
    has = np.isfinite(water)
    if not has.any():
        return np.minimum(around - V.LAND_MARGIN, 0.0).astype(np.float32)
    d, (ii, jj) = ndimage.distance_transform_edt(~has, return_indices=True)
    near = np.minimum(around - np.clip(MARGIN + 0.1 * (d - 1.0), MARGIN, V.LAND_MARGIN), water[ii, jj])
    dry = np.where(d <= 2 * V.NEAR_WATER, near, np.minimum(around - V.LAND_MARGIN, 0.0))
    return np.where(has, water, dry).astype(np.float32)
