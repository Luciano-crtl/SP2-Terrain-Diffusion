"""Where the rivers and lakes of a region run (P8): the terrain decides, on the model's own ground.

The first hydrology (rivers.py until 0.10) laid a network out on the 7.68 km coarse map and carved it into ground the
model had already shaped. Here the water is routed on the ground itself: the floor of every CELL = 8 native px (240 m)
of the model's own 30 m ground (cell_floor), decoded a region ahead of the blocks. Climate (runoff and evaporation) still comes
from the coarse map's hydrology tiles (hydrology.py).

Plan of a region (REGION x REGION blocks, N x N cells):
- priority-flood from the region's exits and the sea; every cell drains to the neighbour it was reached from, going
  along the lowest ground inside a hollow;
- discharge: the runoff accumulated downstream; a lake gives its open-water evaporation back first;
- outlets: every hollow with an outflow has its outlet cut down, deeper with more water and on steeper sills (PASSES
  times, since a cut changes the routing). What is left deep and large enough is a lake; the other hollows are ground
  the fine level (valleys.py) drains or fills;
- closed lakes where the evaporation takes all the water: their level is where the two match.

Regions have to agree without knowing each other, whatever order they are made in:
- each border between two regions is planned first, alone, on a window reaching EDGE cells to both sides (solve_edge, a
  function of the world): which rivers cross it, where, how much water, between which levels, and their course near it;
- a region takes the crossings of its four borders as given (solve_region): rivers leave and enter only there;
- nothing holds a lake across a border: hollows touching it are cut open;
- flow never crosses the corner of a block diagonally, so every crossing belongs to one block edge.

Levels at block edges: the fine ground (30 m) differs from the 240 m ground by tens of metres in the mountains, so the
plan only gives each crossing a band [lo, hi]: the bands of successive crossings of a river do not overlap (they meet
halfway between the plan's levels), so whatever level the fine ground suggests inside its band, the river never climbs.

Geometry: cell p covers native px 8p .. 8p + 7 (centre 8p + 3.5); block b starts at cell SIDE b - SIDE/2; region U holds
blocks REGION U - REGION/2 ... Ground tiles are GROUND cells wide, N // GROUND per region side.
"""
from __future__ import annotations

import threading
from collections import OrderedDict
from pathlib import Path

import numpy as np
from numba import njit
from scipy import ndimage

from . import hydrology as H

CELL = 8                  # native px per cell (the latents' spacing)
SIDE = 64                 # cells per block side
REGION = 8                # blocks per region side
N = SIDE * REGION         # cells per region side (123 km at 30 m)
GROUND = N // 4           # cells per ground tile side
TILES = (N // GROUND + 2) ** 2  # ground tiles a region and its borders need
EDGE = GROUND             # how far an edge's window reaches to each side of it (and past its ends)
Q_MIN = 0.3               # m3/s: the smallest river
BIG = 50.0                # m3/s: rivers of the coarse map from here on leave a region where that map says
CLIMB, MOST_CLIMB = 12.0, 300.0  # m: ... unless a ridge higher than CLIMB sqrt(m3/s) (at most MOST_CLIMB) is in the way
CROSS_CUT = 30.0          # m: how deep one may lie in the ground where it crosses a border the streams there do not cross
VALLEY = 20.0             # m: it crosses no higher than this above the lowest ground of the border near it
APART = 12                # cells: other crossings this close to one made for it go
UPHILL = 15.0             # cells of detour a river takes to save a metre of climb on its way there
RIM = 5                   # cells: no lake this close to a region's border
CUT, CUT_Q = 15.0, 0.5    # m: how deep a river of Q m3/s cuts the outlet of a hollow, CUT Q^CUT_Q ...
CUT_LEAST = 4.0           # ... at least this much ...
CUT_STEEP = 2.0           # ... up to this many times more on a steep sill ...
CUT_MOST = 200.0          # ... and at most this (+ 150 m for rivers of 100 m3/s and more). The hollows left are lakes.
PASSES = 8
LAKE_DEPTH = 15.0         # m: a hollow at least this deep ...
LAKE_KM2 = 1.0            # ... and this large is a lake
SHALLOW = (3.0, 4.0)      # m, km2: a wide hollow is one from this depth on
FILL_CELLS = 6            # cells: smaller hollows are left as the model made them
STUB = 48                 # cells: a border river's course handed to the regions on each side
FROZEN_C = -5.0           # mean annual temperature under which a lake stays frozen (ground to the game)
YEAR_S = H.YEAR_S

NO_LAKE, OPEN, CLOSED, FROZEN = 0, 1, 2, 3


def cell_floor(elev: np.ndarray) -> np.ndarray:
    """The ground the rivers are planned on from the model's 30 m heights (CELL samples a cell): where a river could run
    through each cell. That is the cell's floor (its lowest place three samples wide; the floors of valleys lie tens of
    metres under the cell's mean in the mountains), but no lower than its second lowest side: water that comes in by one
    side has to leave by another, so two valleys that only touch the same cell are not one."""
    h, w = elev.shape
    f = ndimage.uniform_filter(elev.astype(np.float32), 3, mode="nearest")
    c = f.reshape(h // CELL, CELL, w // CELL, CELL)
    sides = np.sort(np.stack([c[:, 0].min(axis=2), c[:, -1].min(axis=2), c[:, :, :, 0].min(axis=1), c[:, :, :, -1].min(axis=1)]), axis=0)
    return np.maximum(c.min(axis=(1, 3)), sides[1])


def region_of(b: int) -> int:
    """The region index (U or V) block row (or column) b belongs to."""
    return (int(b) + REGION // 2) // REGION


def region_start(u: int) -> int:
    """First cell row (or column) of region u."""
    return N * int(u) - SIDE * REGION // 2 - SIDE // 2


def block_start(b: int) -> int:
    return SIDE * int(b) - SIDE // 2


def ground_start(g: int) -> int:
    """First cell of ground tile g (tiles 2u and 2u + 1 are region u's)."""
    return GROUND * int(g) + region_start(0)


# --- kernels ---------------------------------------------------------------------------------------------------------

@njit(cache=True, nogil=True)
def _up(K, I, n, k, i):
    c = n
    while c > 0:
        p = (c - 1) >> 1
        if K[p] <= k:
            break
        K[c] = K[p]
        I[c] = I[p]
        c = p
    K[c] = k
    I[c] = i
    return n + 1


@njit(cache=True, nogil=True)
def _down(K, I, n):
    i0 = I[0]
    n -= 1
    if n > 0:
        k = K[n]
        i = I[n]
        p = 0
        while True:
            c = 2 * p + 1
            if c >= n:
                break
            if c + 1 < n and K[c + 1] < K[c]:
                c += 1
            if K[c] >= k:
                break
            K[p] = K[c]
            I[p] = I[c]
            p = c
        K[p] = k
        I[p] = i
    return i0, n


@njit(cache=True, nogil=True)
def flood(Z, seed, side):
    """Filled levels F, receivers (flat index, -1 at the seeds) and the order cells were reached in (downstream first).
    side: no diagonal step across the corner of a side x side block (0 = any)."""
    h, w = Z.shape
    size = h * w
    z = Z.ravel()
    sd = seed.ravel()
    F = np.full(size, np.inf, np.float32)
    par = np.full(size, -1, np.int32)
    order = np.empty(size, np.int32)
    K = np.empty(size, np.float32)
    I = np.empty(size, np.int32)
    n = 0
    m = 0
    for p in range(size):
        if sd[p]:
            F[p] = z[p]
            n = _up(K, I, n, z[p], p)
    while n > 0:
        p, n = _down(K, I, n)
        order[m] = p
        m += 1
        i = p // w
        j = p - i * w
        f = F[p]
        for a in range(max(i - 1, 0), min(i + 2, h)):
            for b in range(max(j - 1, 0), min(j + 2, w)):
                q = a * w + b
                if F[q] != np.inf:
                    continue
                if side > 0 and a != i and b != j and max(a, i) % side == 0 and max(b, j) % side == 0:
                    continue
                F[q] = f if f > z[q] else z[q]
                par[q] = p
                n = _up(K, I, n, z[q], q)
    return F, par, order[:m]


@njit(cache=True, nogil=True)
def water(Z, F, par, order, qloc, enet):
    """Discharge of every cell with the lakes' evaporation taken out at their outlets, and the hollows: unit per cell,
    and per unit its outlet cell, evaporation, inflow, depth, deepest cell and size."""
    z = Z.ravel()
    size = z.size
    unit = np.full(size, -1, np.int32)
    root = np.empty(size, np.int32)
    nu = 0
    for n in range(order.size):
        p = order[n]
        if par[p] >= 0 and F[p] > z[p] + 0.01:
            r = par[p]
            if unit[r] >= 0 and F[r] == F[p]:
                unit[p] = unit[r]
            else:
                unit[p] = nu
                root[nu] = p
                nu += 1
    root = root[:nu].copy()
    ev = np.zeros(nu)
    dmax = np.zeros(nu, np.float32)
    deep = np.zeros(nu, np.int32)
    cnt = np.zeros(nu, np.int64)
    ql = qloc.ravel()
    en = enet.ravel()
    acc = np.empty(size)
    for p in range(size):
        acc[p] = ql[p]
        u = unit[p]
        if u >= 0:
            ev[u] += en[p]
            cnt[u] += 1
            if F[p] - z[p] > dmax[u]:
                dmax[u] = F[p] - z[p]
                deep[u] = p
    qin = np.zeros(nu)
    for n in range(order.size - 1, -1, -1):
        p = order[n]
        u = unit[p]
        if u >= 0 and root[u] == p:
            qin[u] = acc[p]
            acc[p] = max(acc[p] - max(ev[u], 0.0), 0.0)
        if par[p] >= 0:
            acc[par[p]] += acc[p]
    return acc, unit, root, ev, qin, dmax, deep, cnt


@njit(cache=True, nogil=True)
def incise(Z, Z0, F, par, acc, qin, root, dmax, deep, force, px):
    """Cuts every hollow's outlet down (in Z; Z0 = the uncut ground): by CUT Q^CUT_Q m, more on a steep sill,
    less where the sill is long. force: units drained whole."""
    z = Z.ravel()
    z0 = Z0.ravel()
    n = 0
    look = max(int(4800.0 / px), 4)
    far = Z.size
    for u in range(root.size):
        S = F[root[u]]
        base = min(S, 0.0)  # nothing is cut below the sea: ground under it that the sea does not reach is a lake
        if force[u]:
            lvl = max(S - dmax[u], base)
        else:
            Q = max(acc[root[u]], 0.5 * qin[u])
            if Q < 0.02:
                continue
            p = root[u]
            nn = 0
            while nn < look and par[p] >= 0:
                p = par[p]
                nn += 1
            sl = (S - F[p]) / (max(nn, 1) * px)
            E = max(CUT_LEAST, CUT * Q ** CUT_Q) * min(CUT_STEEP, max(1.0, (sl / 0.005) ** 0.7 if sl > 0 else 1.0))
            E = min(E, CUT_MOST + 150.0 * min(1.0, (Q / 100.0) ** 0.5))
            B = 12.0 * (0.1 * Q ** 0.5 + 0.02)  # km x km: the section of the sill it can take away
            lvl = S
            for _ in range(12):
                lvl = max(S - E, S - dmax[u], base)
                top = -1e9
                L = 0
                p = root[u]
                while p >= 0 and z[p] > lvl:
                    if z0[p] > top:
                        top = z0[p]
                    L += 1
                    p = par[p]
                p = deep[u]
                k = 0
                while p >= 0 and p != root[u] and k < far:
                    if z[p] > lvl and z0[p] > top:
                        top = z0[p]
                    p = par[p]
                    k += 1
                lvl = max(lvl, top - E)
                if (top - lvl) / 1000.0 * L * px / 1000.0 * 0.5 <= B or E < 4.0:
                    break
                E *= 0.8
        if S - lvl < 0.5:
            continue
        n += 1
        p = root[u]
        while p >= 0 and z[p] > lvl and par[p] >= 0:  # an exit keeps its level
            z[p] = lvl
            p = par[p]
        p = deep[u]
        k = 0
        while p >= 0 and p != root[u] and k < far:
            if z[p] > lvl:
                z[p] = lvl
            p = par[p]
            k += 1
    return n


@njit(cache=True, nogil=True)
def bands(F, par, order, q, stop, w, side, qmin, up0):
    """For every river cell whose receiver is in another block: the level of the next fixed point downstream (the next
    crossing, a lake, the sea, the end) and of the nearest one upstream (the lowest over its tributaries; its own head
    when there is none). stop: cells of lakes and the sea; up0: levels of the rivers entering (inf elsewhere)."""
    size = F.size
    nxt = np.full(size, np.nan, np.float32)
    up = up0.copy()
    cross = np.zeros(size, np.bool_)
    for n in range(order.size):
        p = order[n]
        r = par[p]
        if r < 0:
            nxt[p] = F[p]
            continue
        cross[p] = (p // w) // side != (r // w) // side or (p % w) // side != (r % w) // side
        nxt[p] = F[p] if (cross[p] or stop[p]) else nxt[r]
    lo = np.full(size, np.nan, np.float32)
    hi = np.full(size, np.nan, np.float32)
    for n in range(order.size - 1, -1, -1):
        p = order[n]
        if q[p] < qmin and not stop[p]:
            continue
        r = par[p]
        if r < 0:
            continue
        u = F[p] if (up[p] == np.inf or stop[p]) else up[p]
        v = F[p] if (stop[p] or cross[p]) else u
        if v < up[r]:
            up[r] = v
        if cross[p]:
            lo[p] = nxt[r]
            hi[p] = u
    return lo, hi


# --- fields on the cells ---------------------------------------------------------------------------------------------

def climate_fields(hydro, layout, r0: int, r1: int, c0: int, c1: int):
    """Local runoff and net open-water evaporation (m3/s per cell), temperature, and the coarse sea, for cells
    [r0, r1) x [c0, c1), bilinear between the coarse cells' centres. None if a hydrology tile is missing."""
    k = H.CELL_PX // CELL
    a0, a1 = r0 // k - 1, (r1 - 1) // k + 2
    b0, b1 = c0 // k - 1, (c1 - 1) // k + 2
    f = hydro.cells(a0, a1, b0, b1, names=["runoff", "pet", "rain", "temp", "kind"])
    if f is None:
        return None
    fi = (np.arange(r0, r1) + 0.5) / k - 0.5 - a0
    fj = (np.arange(c0, c1) + 0.5) / k - 0.5 - b0
    i, j = fi.astype(np.int64), fj.astype(np.int64)
    ti, tj = (fi - i)[:, None].astype(np.float32), (fj - j)[None, :].astype(np.float32)

    def up(v):
        v = v.astype(np.float32)
        t = v[i] * (1 - ti) + v[i + 1] * ti
        return t[:, j] * (1 - tj) + t[:, j + 1] * tj

    area = (CELL * layout.spacing) ** 2
    qloc = up(f["runoff"]) / 1000.0 * area / YEAR_S
    enet = np.maximum(H.LAKE_EVAP * up(f["pet"]) - up(f["rain"]), 0.0) / 1000.0 * area / YEAR_S
    ci = np.arange(r0, r1) // k - a0
    cj = np.arange(c0, c1) // k - b0
    sea = (f["kind"][np.ix_(ci, cj)] & H.SEA) > 0
    return qloc.astype(np.float32), enet.astype(np.float32), up(f["temp"]), sea


def sea_mask(ground: np.ndarray, coarse_sea: np.ndarray) -> np.ndarray:
    """Cells of the sea: below 0 and connected to the coarse map's sea."""
    lab, n = ndimage.label(ground < 0.0, structure=np.ones((3, 3)))
    if n == 0:
        return np.zeros(ground.shape, dtype=bool)
    ok = np.zeros(n + 1, dtype=bool)
    ok[np.unique(lab[coarse_sea & (ground < 0.0)])] = True
    ok[0] = False
    return ok[lab]


def _noisy(ground: np.ndarray) -> np.ndarray:
    """A few mm of noise: no ties in the flood."""
    h, w = ground.shape
    x = (np.arange(h)[:, None] * 73856093) ^ (np.arange(w)[None, :] * 19349663)
    x = ((x & 0xFFFFF) * 1103515245 + 12345) & 0x7FFFFFFF
    return np.ascontiguousarray((ground + (x % 1000) * 2e-5).astype(np.float32))


def _touching(unit, root, mask):
    out = np.zeros(root.size, dtype=np.bool_)
    u = unit[mask.ravel()]
    out[u[u >= 0]] = True
    return out


def _rim(shape, width=RIM):
    m = np.zeros(shape, dtype=bool)
    m[:width] = m[-width:] = True
    m[:, :width] = m[:, -width:] = True
    return m


# --- the border between two regions ----------------------------------------------------------------------------------

def edge_window(axis: str, u: int, v: int) -> tuple[int, int, int, int]:
    """Cells the border is planned on. axis "h": the north border of region (u, v); "v": its west border."""
    r0, c0 = region_start(u), region_start(v)
    if axis == "h":
        return r0 - EDGE, r0 + EDGE, c0 - EDGE, c0 + N + EDGE
    return r0 - EDGE, r0 + N + EDGE, c0 - EDGE, c0 + EDGE


GATE_FIELDS = ("a", "b", "dir", "q", "lo", "hi", "level", "row", "col", "half")


def solve_edge(axis: str, ground: np.ndarray, qloc, enet, coarse_sea, px: float, coarse_rivers=()) -> dict:
    """The crossings of a border. ground and the fields cover edge_window; the border runs between rows (axis "h") or
    columns EDGE - 1 and EDGE, and its own cells are EDGE .. EDGE + N - 1 along it.

    Returns gates (n x 10, GATE_FIELDS: position of the cell before and after the border, counted along it from its
    start; dir +1 = southwards / eastwards; discharge; the level's band; the plan's level; the step of the coarse map's river it carries, or -1) and paths (n arrays of (row,
    col, level) in window coordinates, both sides). coarse_rivers: (position along the border, dir, m3/s) of the coarse
    map's large rivers crossing it: their water comes from further than the window sees, so the matching crossing takes
    it."""
    if axis == "v":  # the same problem with rows and columns swapped
        out = solve_edge("h", ground.T, qloc.T, enet.T, coarse_sea.T, px, coarse_rivers)
        out["paths"] = [p[:, [1, 0, 2]] for p in out["paths"]]
        return out
    sea = sea_mask(ground, coarse_sea)
    Z0 = _noisy(ground)
    g, paths = _border(Z0, sea, qloc, enet, px)
    low = np.where(sea[EDGE - 1:EDGE + 1].any(axis=0), np.inf, Z0[EDGE - 1:EDGE + 1].max(axis=0))[EDGE:EDGE + N]
    for river in _take_coarse(g, coarse_rivers, low):  # a large one the ground here has no crossing for: it gets one
        made = _open_border(Z0, sea, river) if river[2] >= BIG else None
        if made is None:
            continue
        near = np.abs(g[:, 0] - made[0][0]) < APART  # its valley is not another river's too
        paths = [p for p, n in zip(paths, near) if not n] + [made[1]]
        g = np.vstack([g[~near], made[0]])
    return {"gates": g, "paths": paths}


def _open_border(Z0, sea, river):
    """A crossing for a large river of the coarse map where the valley lies that the border's low ground near it belongs to:
    (its row of gates, its course), or None."""
    reach = 2 * H.CELL_PX // CELL
    w = Z0.shape[1]
    pos, d, q = EDGE + int(river[0]), river[1], river[2]
    a, b = max(pos - reach, EDGE + 4), min(pos + reach, EDGE + N - 4)
    z = np.where(sea, np.inf, Z0)
    up, down = np.s_[EDGE - reach:EDGE - reach // 2, a:b], np.s_[EDGE + reach // 2:EDGE + reach, a:b]
    if d < 0:
        up, down = down, up
    if not np.isfinite(z[up]).any():
        return None
    i, j = np.unravel_index(int(np.argmin(z[up])), z[up].shape)
    start = (up[0].start + int(i)) * w + up[1].start + int(j)
    target = np.zeros(Z0.shape, dtype=bool)
    if np.isfinite(z[down]).any():
        i, j = np.unravel_index(int(np.argmin(z[down])), z[down].shape)
        target[down[0].start + int(i), down[1].start + int(j)] = True
    else:
        target[down] = True
    closed = np.zeros(Z0.shape, dtype=bool)
    closed[EDGE - 1:EDGE + 1] = True
    closed[EDGE - 1:EDGE + 1, a:b] = sea[EDGE - 1:EDGE + 1, a:b]
    way = _way(Z0, start, target, closed, SIDE, UPHILL)
    if way.size < 2:
        return None
    ground = Z0.ravel()[way]
    level = np.maximum(np.minimum.accumulate(ground), ground - CROSS_CUT)
    level = np.minimum.accumulate(level)
    r, c = way // w, way % w
    side = r >= EDGE
    over = np.nonzero(side[1:] != side[:-1])[0]
    if over.size == 0 or ground.max() - ground[0] > min(CLIMB * q ** 0.5, MOST_CLIMB):
        return None
    k = int(over[-1])  # it may touch the border more than once: the last time counts
    f = float(level[k])
    gate = [float(c[k] - EDGE), float(c[k + 1] - EDGE), float(d), float(q), f - 2.0, f + 1.0, f, *(float(x) for x in river[3:6])]
    course = np.column_stack([r, c, level]).astype(np.float64)[max(k - STUB, 0):k + STUB]
    return gate, course


def _border(Z0, sea, qloc, enet, px):
    """The crossings and their courses on the ground Z0 (solve_edge)."""
    h, w = Z0.shape
    seed = sea | _rim((h, w), 1)
    line = np.zeros((h, w), dtype=bool)
    line[EDGE - RIM:EDGE + RIM] = True
    Z = Z0.copy()
    ql = np.ascontiguousarray(np.where(sea, 0.0, qloc).astype(np.float32))
    en = np.ascontiguousarray(np.asarray(enet, dtype=np.float32))
    for _ in range(PASSES):
        F, par, order = flood(Z, seed, SIDE)
        acc, unit, root, ev, qin, dm, deep, cnt = water(Z, F, par, order, ql, en)
        if incise(Z, Z0, F, par, acc, qin, root, dm, deep, _touching(unit, root, line), px) == 0:
            break
    F, par, order = flood(Z, seed, SIDE)
    acc, unit, root, ev, qin, dm, deep, cnt = water(Z, F, par, order, ql, en)
    lake = _lakes(Z, unit, root, ev, qin, dm, cnt, _touching(unit, root, line), en, px)[0]
    stop = (lake | sea).ravel()
    lo, hi = bands(F, par, order, acc, stop, w, SIDE, Q_MIN, np.full(h * w, np.inf, np.float32))
    gates, paths = [], []
    for i in (EDGE - 1, EDGE):
        for j in range(EDGE, EDGE + N):
            p = i * w + j
            r = int(par[p])
            if r < 0 or r // w == i or r // w not in (EDGE - 1, EDGE) or acc[p] < Q_MIN or stop[p] or stop[r]:
                continue
            b = r % w
            if b < EDGE or b >= EDGE + N:
                continue
            f, n_, u_ = float(F[p]), float(lo[p]), float(hi[p])
            gates.append([j - EDGE, b - EDGE, 1.0 if i == EDGE - 1 else -1.0, float(acc[p]),
                          f - 0.25 * max(f - n_, 0.0), f + min(0.25 * max(u_ - f, 0.0), 3.0), f, -1.0, -1.0, -1.0])
            paths.append(_course(F, par, acc, stop, p, w))
    g = np.array(gates, dtype=np.float64).reshape(-1, len(GATE_FIELDS))
    return g, paths


def _course(F, par, acc, stop, p, w):
    """A river's cells and levels around the border crossing at p: STUB cells down, and up its largest tributaries."""
    out = []
    r = int(par[p])
    for _ in range(STUB):
        if r < 0 or stop[r]:
            break
        out.append((r // w, r % w, float(F[r])))
        r = int(par[r])
    c = int(p)
    for _ in range(STUB):
        out.append((c // w, c % w, float(F[c])))
        best, bq = -1, Q_MIN
        i, j = c // w, c % w
        for a in range(max(i - 1, 0), min(i + 2, F.size // w)):
            for b in range(max(j - 1, 0), min(j + 2, w)):
                k = a * w + b
                if par[k] == c and acc[k] >= bq and not stop[k]:
                    best, bq = k, acc[k]
        if best < 0:
            break
        c = best
    return np.array(out, dtype=np.float64).reshape(-1, 3)


def _take_coarse(g, coarse_rivers, low=None, reach=2 * H.CELL_PX // CELL):
    """Gives the coarse map's large rivers to the largest crossing near them in the same direction, with their step (its
    id in the last columns): one in the valley there, not a stream up its side (low: the ground along the border).
    Returns the rivers that found none."""
    used = set()
    lost = []
    for river in sorted(coarse_rivers, key=lambda x: -x[2]):
        pos, d, q = river[:3]
        best = None
        floor = np.inf if low is None else float(low[max(int(pos) - reach, 0):int(pos) + reach].min(initial=np.inf))
        for k in range(g.shape[0]):
            if k in used or g[k, 2] != d or abs(g[k, 0] - pos) > reach or g[k, 6] > floor + VALLEY:
                continue
            if best is None or g[k, 3] > g[best, 3]:
                best = k
        if best is None:
            lost.append(river)
            continue
        used.add(best)
        g[best, 3] = max(g[best, 3], q)
        g[best, 7:10] = river[3:6] if len(river) > 3 else -1.0
    return lost


def _coarse_steps(hydro, r0: int, c0: int, h: int, w: int, q_min: float):
    """The steps of the coarse map's rivers out of the cells [r0, r0 + h) x [c0, c0 + w): {(row, col, half): (row from, col
    from, row to, col to, m3/s)}. A step across the corner of four regions is made in two (halves 0 and 1), by way of the
    region below or above: every step crosses one border."""
    f = hydro.cells(r0, r0 + h, c0, c0 + w, names=["q", "rcv", "kind"])
    if f is None:
        return {}
    n = N // (H.CELL_PX // CELL)
    first = region_start(0) // (H.CELL_PX // CELL)
    out = {}
    for i, j in zip(*np.nonzero((f["q"] >= q_min) & (f["rcv"] >= 0) & ((f["kind"] & H.SEA) == 0))):
        di, dj = H.D8[int(f["rcv"][i, j])]
        a, b, q = r0 + int(i), c0 + int(j), float(f["q"][i, j])
        x, y = a + di, b + dj
        if (a - first) // n != (x - first) // n and (b - first) // n != (y - first) // n:
            out[a, b, 0] = (a, b, x, b, q)
            out[a, b, 1] = (x, b, x, y, q)
        else:
            out[a, b, 0] = (a, b, x, y, q)
    return out


def coarse_crossings(hydro, axis: str, u: int, v: int, q_min: float = 20.0):
    """The coarse map's rivers across a border: (position of the middle of the cell along it, in cells; dir; m3/s; the
    step's id: row, col, half)."""
    k = H.CELL_PX // CELL
    r0, c0 = region_start(u) // k, region_start(v) // k
    n = N // k
    out = []
    if axis == "h":
        for key, (a, b, x, _, q) in _coarse_steps(hydro, r0 - 1, c0, 2, n, q_min).items():
            if {a, x} == {r0 - 1, r0} and c0 <= b < c0 + n:
                out.append(((b - c0) * k + k // 2, float(x - a), q, *key))
    else:
        for key, (a, b, _, y, q) in _coarse_steps(hydro, r0 - 1, c0 - 1, n + 2, 2, q_min).items():
            if {b, y} == {c0 - 1, c0} and r0 <= a < r0 + n:
                out.append(((a - r0) * k + k // 2, float(y - b), q, *key))
    return out


def coarse_links(hydro, u: int, v: int) -> list:
    """Where the coarse map's large rivers (BIG) run through a region: (where one comes in: the id of its step, or the
    coarse cell it starts in; the id of the step it leaves by, or None: it ends in the sea here; m3/s at that end)."""
    k = H.CELL_PX // CELL
    r0, c0 = region_start(u) // k, region_start(v) // k
    n = N // k
    steps = _coarse_steps(hydro, r0 - 1, c0 - 1, n + 2, n + 2, 1.0)
    f = hydro.cells(r0 - 1, r0 + n + 1, c0 - 1, c0 + n + 1, names=["kind"])
    inside = lambda a, b: r0 <= a < r0 + n and c0 <= b < c0 + n
    starts = []
    fed = set()
    for key, (a, b, x, y, q) in steps.items():
        if q < BIG:
            continue
        if key[2] == 0 and (*key[:2], 1) in steps:
            pass  # the cell on the way is not a river's own
        else:
            fed.add((x, y))
        if inside(x, y) and not inside(a, b):
            starts.append((key, key))
    for key, (a, b, x, y, q) in steps.items():
        if q >= BIG and key[2] == 0 and inside(a, b) and (a, b) not in fed:
            starts.append(((a - r0, b - c0), key))
    out = []
    for start, key in starts:
        for _ in range(4 * n * n):
            _, _, x, y, q = steps[key]
            if not inside(x, y):
                out.append((start, key, q))
                break
            nxt = (key[0], key[1], 1) if key[2] == 0 and (key[0], key[1], 1) in steps else (x, y, 0)
            if nxt not in steps:
                if int(f["kind"][x - r0 + 1, y - c0 + 1]) & H.SEA:
                    out.append((start, None, q))
                break
            key = nxt
    return out


@njit(cache=True, nogil=True)
def _way(Z, start, target, closed, side, uphill):
    """The cheapest way for a river from start to the nearest target cell: its length (cells) + uphill x the metres it
    climbs. No diagonal step across a block's corner. Flat indices, start first (empty: there is none)."""
    h, w = Z.shape
    z = Z.ravel()
    tg = target.ravel()
    cl = closed.ravel()
    size = h * w
    cost = np.full(size, np.inf, np.float32)
    back = np.full(size, -1, np.int32)
    K = np.empty(8 * size, np.float32)
    I = np.empty(8 * size, np.int32)
    cost[start] = 0.0
    n = _up(K, I, 0, np.float32(0.0), start)
    end = -1
    while n > 0:
        k = K[0]
        p, n = _down(K, I, n)
        if k > cost[p]:
            continue
        if tg[p]:
            end = p
            break
        i = p // w
        j = p - i * w
        for a in range(max(i - 1, 0), min(i + 2, h)):
            for b in range(max(j - 1, 0), min(j + 2, w)):
                q = a * w + b
                if cl[q] or q == p:
                    continue
                slant = a != i and b != j
                if slant and max(a, i) % side == 0 and max(b, j) % side == 0:
                    continue
                c = k + (1.4142 if slant else 1.0) + uphill * max(z[q] - z[p], 0.0)
                if c < cost[q]:
                    cost[q] = c
                    back[q] = p
                    n = _up(K, I, n, np.float32(c), q)
    out = []
    p = end
    while p >= 0:
        out.append(p)
        p = back[p]
    return np.array(out[::-1], dtype=np.int64) if end >= 0 else np.empty(0, dtype=np.int64)


def _dig(Z0, way, top, q, drop):
    """Opens a river's way through the ground (Z0, in place): never rising, drop m deeper than it has to be so that no other
    valley beside it takes the water, no more than a river of q m3/s cuts."""
    z = Z0.ravel()
    g = z[way]
    low = np.minimum.accumulate(np.minimum(g, top))
    k = np.arange(way.size)
    low = low - drop * np.minimum(np.minimum(k, k[::-1]) / 8.0, 1.0)
    low = np.maximum(low, g - min(max(CUT_LEAST, CUT * q ** CUT_Q) * CUT_STEEP, CUT_MOST + 150.0))
    z[way] = np.minimum(g, np.maximum(low, np.minimum(g, 0.5)))


def _lead(Z0, links, gate_at, sea, flood_):
    """Makes the coarse map's large rivers leave a region where it says they do: their way from where they come in (or
    start) to that crossing, along the valleys there are, is opened until the water takes it. gate_at: the cell and level of a
    crossing by its step's id. Returns how many still go elsewhere."""
    k = H.CELL_PX // CELL
    owner = np.full(Z0.shape, -1, np.int32)
    ends = {}
    todo = []
    missed = 0
    Zv = Z0.copy()  # with the ways found so far open: later rivers may join them
    level = lambda start: gate_at[start][1] if start in gate_at else np.inf
    # the largest first; of those that leave together the lowest, whose way the others can follow
    for start, end, q in sorted(links, key=lambda x: (-x[2], str(x[1]), level(x[0]))):
        if end is not None and end not in gate_at or end is None and not sea.any():
            continue
        if len(start) == 3:
            if start not in gate_at:
                continue
            (i, j), top = gate_at[start]
        else:
            a, b = start[0] * k, start[1] * k
            m = np.where(sea[a:a + k, b:b + k], np.inf, Z0[a:a + k, b:b + k])
            i, j = np.unravel_index(int(np.argmin(m)), m.shape)
            if not np.isfinite(m[i, j]):
                continue
            i, j = a + int(i), b + int(j)
            top = float(Z0[i, j])
        mine = ends.setdefault(end, len(ends))
        target = sea.copy()
        if end is not None:
            target[:] = False
            target[gate_at[end][0]] = True
        closed = (owner >= 0) & (owner != mine) & ~target
        if end is not None:
            closed |= sea
        way = _way(Zv, i * N + j, target, closed, SIDE, UPHILL)
        if way.size < 2:
            continue
        g = Z0.ravel()[way]
        if float((g - np.minimum.accumulate(np.minimum(g, top))).max()) > min(CLIMB * q ** 0.5, MOST_CLIMB):
            missed += 1
            continue
        o = owner.ravel()
        o[way[o[way] < 0]] = mine
        Zv.ravel()[way] = np.minimum.accumulate(np.minimum(Zv.ravel()[way], top))
        todo.append((way, top, q, end, mine))
    lost = 0
    for drop in (1.0, 4.0, 12.0, 30.0):
        wrong = []
        F, par = flood_(Z0)[:2]
        for t in todo:
            way, top, q, end, mine = t
            p = int(way[0])
            while par[p] >= 0:
                p = int(par[p])
            ok = sea.ravel()[p] if end is None else p == gate_at[end][0][0] * N + gate_at[end][0][1]
            if not ok:
                wrong.append(t)
        lost = len(wrong)
        if not wrong:
            break
        for way, top, q, end, mine in wrong:
            _dig(Z0, way, top, q, drop)
    else:
        F, par = flood_(Z0)[:2]
        lost = 0
        for way, top, q, end, mine in todo:
            p = int(way[0])
            while par[p] >= 0:
                p = int(par[p])
            lost += not (sea.ravel()[p] if end is None else p == gate_at[end][0][0] * N + gate_at[end][0][1])
    return lost + missed


def _agree(acc, par, stop, exits):
    """Makes the discharge at every exit what the next region was told (exits: flat cell, m3/s): the difference is spread
    along the river's main stem upstream, so it grows or shrinks on the way instead of at the border. Changes acc."""
    a = acc.reshape(N, N)
    for p, q in exits:
        stem = [p]
        c = p
        while True:
            i, j = c // N, c % N
            best, most = -1, Q_MIN
            for x in range(max(i - 1, 0), min(i + 2, N)):
                for y in range(max(j - 1, 0), min(j + 2, N)):
                    k = x * N + y
                    if par[k] == c and a[x, y] >= most and not stop[k]:
                        best, most = k, a[x, y]
            if best < 0:
                break
            c = best
            stem.append(c)
        w = 1.0 - np.arange(len(stem)) / max(len(stem) - 1, 1)  # nothing at its head: it may be an entry
        acc[stem] = np.maximum(acc[stem] + (q - acc[p]) * w, Q_MIN)


def _lakes(Z, unit, root, ev, qin, dmax, cnt, banned, enet, px):
    """Lakes left in the ground Z: open ones full to their outlet, closed ones up to where evaporation takes the inflow.
    Returns (mask, closed mask, per-cell level of the closed ones)."""
    a = px * px / 1e6
    ok = (((dmax > LAKE_DEPTH) & (cnt * a > LAKE_KM2)) | ((dmax > SHALLOW[0]) & (cnt * a > SHALLOW[1]))) & ~banned
    opn = qin >= ev
    z = Z.ravel()
    sel = unit >= 0
    mask = np.zeros(z.size, dtype=bool)
    mask[sel] = (ok & opn)[unit[sel]]
    closed = np.zeros(z.size, dtype=bool)
    level = np.full(z.size, np.nan, np.float32)
    cl = ok & ~opn
    idx = np.nonzero(np.r_[cl, False][unit])[0]
    if idx.size:
        idx = idx[np.lexsort((z[idx], unit[idx]))]
        us = unit[idx]
        st = np.r_[0, np.nonzero(np.diff(us))[0] + 1, us.size]
        e = enet.ravel()
        for k in range(st.size - 1):
            c = idx[st[k]:st[k + 1]]
            n = int(np.searchsorted(np.cumsum(e[c]), qin[us[st[k]]]))
            if n * a > 0.3 and n < c.size and z[c[n]] - z[c[0]] > 1.0:
                closed[c[:n]] = True
                level[c[:n]] = z[c[n]]
    mask |= closed
    return mask.reshape(Z.shape), closed.reshape(Z.shape), level.reshape(Z.shape)


# --- a region --------------------------------------------------------------------------------------------------------

def _sinks(Z, F, low, seed, taken):
    """Ends for the rivers entering a region below all its exits (low: (level, cell) of the entries): the lowest ground
    of the hollow they come into, dug under the lowest of them. Marks them in seed and Z; returns [(cell, level)].
    An entry still too low with one of those (taken) near it is led there straight: an exit beside it got it first."""
    z, out = Z.ravel(), []
    flat = F.reshape(N, N)
    far = ~_rim((N, N), RIM + 12)
    done = set()
    for lo, k in sorted(low):
        if k in done:
            continue
        i, j = k // N, k % N
        old = [(np.hypot(c // N - i, c % N - j), c) for c, lvl in taken if lvl < lo]
        if old and min(old)[0] < 100:
            c = min(old)[1]
            t = np.linspace(0.0, 1.0, 2 * int(min(old)[0]) + 2)
            a = np.round(i + (c // N - i) * t).astype(int)
            b = np.round(j + (c % N - j) * t).astype(int)
            way = a * N + b
            way = way[~seed.ravel()[way]]
            z[way] = np.minimum(z[way], lo)
            done.add(k)
            continue
        lab, _ = ndimage.label((flat <= F[k] + 0.01) & (flat > Z - 0.01), np.ones((3, 3)))
        same = lab == lab.ravel()[k]
        done.update(c for _, c in low if same.ravel()[c])
        ok = np.nonzero((same & far).ravel())[0]
        if ok.size == 0:
            ok = np.nonzero(far.ravel())[0]
            c = int(ok[np.argmin((ok // N - i) ** 2 + (ok % N - j) ** 2)])
        else:
            c = int(ok[np.argmin(z[ok])])
        if any(c == s[0] for s in taken):
            continue
        lvl = float(lo - 0.5)
        z[c] = lvl
        seed.ravel()[c] = True
        out.append((c, lvl))
    return out


def _pond(Z0, k, q, px):
    """The cells of a terminal lake around cell k: the lowest ground near it, larger with more water."""
    i, j = k // N, k % N
    n = float(np.clip(6.0 * np.sqrt(q), 12.0, 250.0))
    a, b = np.ogrid[:N, :N]
    d = np.hypot(a - i, b - j)
    near = d < 2.0 * np.sqrt(n / np.pi) + 1.0
    cost = np.where(near, np.maximum(Z0 - Z0[i, j], 0.0) + 2.0 * d, np.inf)
    top = np.sort(cost[near])[min(int(n), int(near.sum()) - 1)]
    lab, _ = ndimage.label(cost <= top, np.ones((3, 3)))
    return lab == lab[i, j]


def half_level(level, vertical: float):
    """The level nearest to `level` (raw m) whose exaggerated height a half float holds exactly (Crest keeps it in R16)."""
    v = float(vertical) if vertical else 1.0
    return np.float16(np.asarray(level, dtype=np.float64) * v).astype(np.float64) / v


def solve_region(u: int, v: int, ground: np.ndarray, qloc, enet, temp, sea: np.ndarray, edges: dict, px: float,
                 vertical: float = 1.0, links=()) -> dict:
    """The plan of region (u, v) from its ground (N x N cells) and fields, its sea, and its four borders: edges["n"],
    ["s"], ["w"], ["e"] as solve_edge returns them (a gate's dir is absolute: +1 = south / east). links: coarse_links."""
    Z0 = _noisy(ground)
    border = _rim((N, N), 1)
    seed = sea | border
    gates = []  # (cell inside, out?, q, lo, hi)
    gate_at = {}  # the crossings of the coarse map's large rivers, by their step
    for side in ("n", "s", "w", "e"):
        e = edges[side]
        first = side in ("n", "w")  # the border before our first row / column
        off = {"n": (-EDGE, -EDGE), "s": (N - EDGE, -EDGE), "w": (-EDGE, -EDGE), "e": (-EDGE, N - EDGE)}[side]
        for g, path in zip(e["gates"], e["paths"]):
            into = (g[2] > 0) == first
            pos = int(g[1] if into else g[0])
            cell = {"n": (0, pos), "s": (N - 1, pos), "w": (pos, 0), "e": (pos, N - 1)}[side]
            gates.append((cell, not into, g[3], g[4], g[5]))
            if len(g) > 7 and g[9] >= 0:
                gate_at[tuple(int(x) for x in g[7:10])] = (cell, float(g[4] if into else g[5]))
            pi = path[:, 0].astype(np.int64) + off[0]
            pj = path[:, 1].astype(np.int64) + off[1]
            ok = (pi >= 0) & (pj >= 0) & (pi < N) & (pj < N)
            np.minimum.at(Z0, (pi[ok], pj[ok]), path[ok, 2].astype(np.float32))
    ql = np.ascontiguousarray(np.where(sea, 0.0, qloc).astype(np.float32))
    ql_own = ql.copy()  # what each cell gives itself
    inside = []
    up0 = np.full(N * N, np.inf, np.float32)
    for (i, j), out, q, lo, hi in gates:
        if out:
            if not sea[i, j]:
                Z0[i, j] = hi
        else:
            Z0[i, j] = min(Z0[i, j], lo)
            ql[i, j] += q
            a, b = slice(max(i - 3, 0), i + 4), slice(max(j - 3, 0), j + 4)
            seed[a, b] = sea[a, b]
            up0[i * N + j] = min(up0[i * N + j], lo)
            inside.append((i, j, lo))
    out_cells = np.zeros((N, N), dtype=bool)
    for (i, j), out, *_ in gates:
        if out:
            seed[i, j] = True
            out_cells[i, j] = True
    en = np.ascontiguousarray(np.asarray(enet, dtype=np.float32))
    rim = _rim((N, N))
    for (i, j), _ in gate_at.values():  # nothing leaves beside the crossing of a large river
        a, b = slice(max(i - 10, 0), i + 11), slice(max(j - 10, 0), j + 11)
        seed[a, b] &= out_cells[a, b] | sea[a, b]
    strays = _lead(Z0, links, gate_at, sea, lambda z: flood(z, seed, SIDE)) if links else 0
    Z = Z0.copy()
    zf = Z.ravel()

    def passes(n):
        for _ in range(n):
            F, par, order = flood(Z, seed, SIDE)
            acc, unit, root, ev, qin, dm, deep, cnt = water(Z, F, par, order, ql, en)
            if incise(Z, Z0, F, par, acc, qin, root, dm, deep, _touching(unit, root, rim), px) == 0:
                break

    passes(PASSES)
    sinks = []  # (cell, level): terminal lakes where water comes in below every way out
    for attempt in range(10):
        F, par, order = flood(Z, seed, SIDE)
        acc = water(Z, F, par, order, ql, en)[0]
        again = False
        # a river leaves at a crossing or not at all: close the border where one found another way out
        if attempt < 3 and out_cells.any():
            for i, j in zip(*np.nonzero((acc.reshape(N, N) >= Q_MIN) & border & seed & ~out_cells & ~sea)):
                a, b = slice(max(i - 8, 0), i + 9), slice(max(j - 8, 0), j + 9)
                seed[a, b] &= out_cells[a, b] | sea[a, b]
                again = True
        # the water coming in never has to climb
        for i, j, lo in inside:
            k = i * N + j
            while k >= 0 and F[k] > lo + 0.01:
                if par[k] < 0:
                    break  # this exit is above the entry: the fine level bridges it
                if zf[k] > lo:
                    zf[k] = lo
                    again = True
                k = int(par[k])
        if (not again or attempt >= 3) and attempt < 8:
            F = flood(Z, seed, SIDE)[0]
            low = [(lo, i * N + j) for i, j, lo in inside if F[i * N + j] > lo + 0.5]
            if low:
                sinks += _sinks(Z, F, low, seed, sinks)
                again = True
        if not again:
            break
        if attempt < 7:  # the last rounds only dig the entries' ways
            passes(2)
    F, par, order = flood(Z, seed, SIDE)
    acc, unit, root, ev, qin, dm, deep, cnt = water(Z, F, par, order, ql, en)
    climbs = sum(1 for i, j, lo in inside if F[i * N + j] > lo + 0.5)
    lost = int(((acc.reshape(N, N) >= Q_MIN) & border & seed & ~out_cells & ~sea).sum())
    # a lake may come near the border where it is shallow there (the strip itself is filled)
    edge = _touching(unit, root, rim & (F.reshape(N, N) - Z > SHALLOW[0]))
    lake, closed, clevel = _lakes(Z, unit, root, ev, qin, dm, cnt, edge, en, px)
    lake &= ~sea & ~rim
    closed &= lake
    lab = np.where(lake, unit.reshape(N, N), -1).astype(np.int32)
    for n, (k, lvl) in enumerate(sinks):
        under, _ = ndimage.label(Z0 < lvl, np.ones((3, 3)))
        blob = _pond(Z0, k, float(acc[k]), px)
        if under.ravel()[k]:
            blob |= under == under.ravel()[k]
        blob &= ~sea & ~lake & ~rim
        lake |= blob
        closed |= blob
        clevel[blob] = lvl
        lab[blob] = root.size + n
    level = np.where(closed, clevel, F.reshape(N, N))
    level = np.where(lake, half_level(level, vertical), np.nan).astype(np.float32)
    kind = np.zeros((N, N), dtype=np.uint8)
    kind[lake] = OPEN
    kind[closed] = CLOSED
    stats = []
    for k in np.unique(lab[lake]):
        m = lab == k
        if float(temp[m].mean()) < FROZEN_C:
            kind[m] = FROZEN
        stats.append((int(k), float(level[m].max()), float(m.sum() * px * px / 1e6), int(kind[m].max())))
    F2 = np.where(lake, level, F.reshape(N, N)).astype(np.float32).ravel()
    # hollows with a river that are neither drained nor a lake: the fine level fills them
    wet = np.zeros(root.size + 1, dtype=bool)
    u_ = unit[(acc >= Q_MIN) & (unit >= 0)]
    wet[u_] = True
    wet[:-1] &= cnt >= FILL_CELLS
    fill = wet[unit].reshape(N, N) & ~lake & ~sea
    stop = (lake | sea).ravel()
    made = float(max((abs(q - acc[i * N + j]) for (i, j), out, q, *_ in gates if out), default=0.0))
    _agree(acc, par, stop, [(i * N + j, q) for (i, j), out, q, *_ in gates if out and not sea[i, j]])
    nlo, nhi = bands(F2, par, order, acc, stop, N, SIDE, Q_MIN, up0)
    code = np.full(N * N, -1, dtype=np.int8)
    p = np.nonzero(par >= 0)[0]
    lut = np.full((3, 3), -1, dtype=np.int8)
    for k, (a, b) in enumerate(H.D8):
        lut[a + 1, b + 1] = k
    code[p] = lut[par[p] // N - p // N + 1, par[p] % N - p % N + 1]
    shape = (N, N)
    cut = ground - Z
    cut = cut[cut > 1.0]
    return {
        "ground": ground.astype(np.float32), "level": F2.reshape(shape), "q": acc.astype(np.float32).reshape(shape),
        "rcv": code.reshape(shape), "qloc": ql_own, "lake": lab, "kind": kind, "sea": sea, "fill": fill,
        # bands: halfway to the neighbouring fixed points of the river
        "lo": (0.5 * (F2 + nlo)).astype(np.float32).reshape(shape),
        "hi": (0.5 * (F2 + nhi)).astype(np.float32).reshape(shape),
        "lakes": np.array(stats, dtype=np.float64).reshape(-1, 4),
        "info": {"gates": len(gates), "lostExits": lost, "climbs": climbs, "strays": strays, "unmatched": round(made, 1), "sinks": len(sinks), "lakes": len(stats),
                 "lakeKm2": round(float(lake.sum() * px * px / 1e6), 1),
                 "riverKm": round(float(((acc >= Q_MIN) & ~stop).sum() * px * 1.2 / 1000.0)),
                 "largest": round(float(np.where(sea.ravel(), 0.0, acc).max()), 1),
                 "cutP50P99": [round(float(x), 1) for x in np.percentile(cut, [50, 99])] if cut.size else [0.0, 0.0]},
    }


# --- store -----------------------------------------------------------------------------------------------------------

class PlanStore:
    """A world's ground tiles, borders and region plans: memory (LRU) + disk, in the hydrology folder of its settings:
    g_<a>_<b>.npy ground (m, before the vertical exaggeration), e_<axis>_<u>_<v>.npz a border, p_<u>_<v>.npz a plan,
    s_<a>_<b>.npz the ground tile two samples at a time, for the airfields (civ/airfields.py)."""

    KEEP = {"g": 256, "e": 48, "p": 9, "s": 0}

    def __init__(self, folder: Path):
        self.folder = Path(folder)
        self.lock = threading.Lock()
        self.mem = {k: OrderedDict() for k in self.KEEP}

    def _get(self, kind, key, name, load):
        with self.lock:
            m = self.mem[kind]
            if key in m:
                m.move_to_end(key)
                return m[key]
        path = self.folder / name
        if not path.exists():
            return None
        try:
            val = load(path)
        except Exception:
            return None
        self._remember(kind, key, val)
        return val

    def _remember(self, kind, key, val):
        with self.lock:
            m = self.mem[kind]
            m[key] = val
            m.move_to_end(key)
            while len(m) > self.KEEP[kind]:
                m.popitem(last=False)

    def _write(self, name, write):
        path = self.folder / name
        tmp = path.with_name("tmp_" + path.name)
        write(tmp)
        tmp.replace(path)

    def _has(self, kind, key, name) -> bool:
        with self.lock:
            if key in self.mem[kind]:
                return True
        return (self.folder / name).exists()

    def ground(self, a: int, b: int):
        return self._get("g", (a, b), f"g_{a}_{b}.npy", np.load)

    def has_ground(self, a: int, b: int) -> bool:
        return self._has("g", (a, b), f"g_{a}_{b}.npy")

    def put_ground(self, a: int, b: int, z: np.ndarray):
        z = z.astype(np.float32)
        self._write(f"g_{a}_{b}.npy", lambda p: np.save(p, z))
        self._remember("g", (a, b), z)

    def survey(self, a: int, b: int):
        def load(p):
            with np.load(p) as z:
                return z["half_m"].astype(np.float32) * 0.5
        val = self._get("s", (a, b), f"s_{a}_{b}.npz", load)
        if val is None:
            (self.folder / f"s_{a}_{b}.npz").unlink(missing_ok=True)  # damaged: has_survey() must not say it is there
        return val

    def has_survey(self, a: int, b: int) -> bool:
        return self._has("s", (a, b), f"s_{a}_{b}.npz")

    def put_survey(self, a: int, b: int, ground: np.ndarray):
        """ground: the tile's native samples (m, before the vertical exaggeration)."""
        n = len(ground) // 2
        z = ground.reshape(n, 2, n, 2).mean(axis=(1, 3))
        z = np.clip(np.rint(z * 2.0), -32767, 32767).astype(np.int16)
        self._write(f"s_{a}_{b}.npz", lambda p: np.savez_compressed(p, half_m=z))

    def ground_window(self, r0: int, r1: int, c0: int, c1: int) -> np.ndarray | None:
        """The ground of cells [r0, r1) x [c0, c1), None if a tile is missing."""
        out = np.empty((r1 - r0, c1 - c0), dtype=np.float32)
        s = ground_start(0)
        for a in range((r0 - s) // GROUND, (r1 - 1 - s) // GROUND + 1):
            for b in range((c0 - s) // GROUND, (c1 - 1 - s) // GROUND + 1):
                t = self.ground(a, b)
                if t is None:
                    return None
                ga, gb = ground_start(a), ground_start(b)
                i0, i1, j0, j1 = max(r0, ga), min(r1, ga + GROUND), max(c0, gb), min(c1, gb + GROUND)
                out[i0 - r0:i1 - r0, j0 - c0:j1 - c0] = t[i0 - ga:i1 - ga, j0 - gb:j1 - gb]
        return out

    def edge(self, axis: str, u: int, v: int):
        def load(p):
            with np.load(p) as z:
                n = z["n"]
                return {"gates": z["gates"], "paths": np.split(z["path"], np.cumsum(n)[:-1]) if n.size else []}
        return self._get("e", (axis, u, v), f"e_{axis}_{u}_{v}.npz", load)

    def put_edge(self, axis: str, u: int, v: int, e: dict):
        n = np.array([len(p) for p in e["paths"]], dtype=np.int64)
        path = np.concatenate(e["paths"]) if n.size else np.zeros((0, 3))
        self._write(f"e_{axis}_{u}_{v}.npz", lambda p: np.savez_compressed(p, gates=e["gates"], n=n, path=path))
        self._remember("e", (axis, u, v), e)

    def region(self, u: int, v: int):
        def load(p):
            with np.load(p) as z:
                return {k: z[k] for k in z.files}
        return self._get("p", (u, v), f"p_{u}_{v}.npz", load)

    def has_region(self, u: int, v: int) -> bool:
        return self._has("p", (u, v), f"p_{u}_{v}.npz")

    def put_region(self, u: int, v: int, plan: dict):
        arrays = {k: a for k, a in plan.items() if isinstance(a, np.ndarray)}
        self._write(f"p_{u}_{v}.npz", lambda p: np.savez_compressed(p, **arrays))
        self._remember("p", (u, v), arrays)

    def missing_ground(self, u: int, v: int) -> list[tuple[int, int]]:
        """Ground tiles region (u, v) and its borders still need."""
        k = N // GROUND
        return [(a, b) for a in range(k * u - 1, k * u + k + 1) for b in range(k * v - 1, k * v + k + 1)
                if not self.has_ground(a, b)]


def region_edges(u: int, v: int) -> dict:
    return {"n": ("h", u, v), "s": ("h", u + 1, v), "w": ("v", u, v), "e": ("v", u, v + 1)}


def cells_needed(u: int, v: int) -> tuple[int, int, int, int]:
    """The coarse cells whose hydrology region (u, v) and its borders need (for HydroStore.missing)."""
    k = H.CELL_PX // CELL
    r0, c0 = region_start(u) - EDGE, region_start(v) - EDGE
    return r0 // k - 1, (r0 + N + 2 * EDGE - 1) // k + 2, c0 // k - 1, (c0 + N + 2 * EDGE - 1) // k + 2


def make_region(store: PlanStore, hydro, layout, u: int, v: int) -> dict:
    """Plans region (u, v) and whichever of its borders are missing. Its ground tiles and the hydrology tiles of
    cells_needed have to be there."""
    px = CELL * layout.spacing
    edges = {}
    for side, (axis, a, b) in region_edges(u, v).items():
        e = store.edge(axis, a, b)
        if e is None:
            win = edge_window(axis, a, b)
            g = store.ground_window(*win)
            qloc, enet, _, csea = climate_fields(hydro, layout, *win)
            e = solve_edge(axis, g, qloc, enet, csea, px, coarse_crossings(hydro, axis, a, b))
            store.put_edge(axis, a, b, e)
        edges[side] = e
    r0, c0 = region_start(u), region_start(v)
    win = (r0 - EDGE, r0 + N + EDGE, c0 - EDGE, c0 + N + EDGE)
    g = store.ground_window(*win)
    qloc, enet, temp, csea = climate_fields(hydro, layout, *win)
    core = (slice(EDGE, EDGE + N), slice(EDGE, EDGE + N))
    sea = np.ascontiguousarray(sea_mask(g, csea)[core])
    plan = solve_region(u, v, np.ascontiguousarray(g[core]), qloc[core], enet[core], temp[core], sea, edges, px,
                        layout.s.vertical_exaggeration, coarse_links(hydro, u, v))
    store.put_region(u, v, plan)
    return plan
