"""The rivers and lakes of a region's plan (drainage.py) in a 30 m block: courses, valleys, beds, water levels (P8).

Inside a block the plan only says what joins what: every river enters and leaves at gates on the block's edges, starts
at a head or a lake's outlet, and ends at a gate, a lake or the sea. The course in between is the fine ground's own
lowest way (a priority-flood from the exits, each exit only over the ground the plan drains to it), so the rivers run in
the valleys the model made. Where that way has to climb a rise, the river is cut through it and the cut opens as a
valley whose sides meet the ground; along the way a river's level never rises.

Block edges. Two neighbours never see each other, so everything on the shared line is a function of the line alone:
- a gate sits at the lowest ground near the plan's crossing, at that ground's level inside the plan's band. The first
  block to need it stores it (GateStore: the two blocks' edge heights differ by less than a millimetre, which could
  move an argmin);
- the line's final profile comes from its ground and its gates (the valleys' cross-sections), and the carving inside the
  block eases into it: at r px from the edge it may differ from the line's cut by EASE x r at most.
Lakes are a function of the sample (the plan's cells around it), so their beds and shores meet by themselves.
"""
from __future__ import annotations

import numpy as np
from numba import njit
from scipy import ndimage

from . import drainage as D
from . import hydrology as H
from .drainage import CELL, N, Q_MIN, SIDE, _down, _up
from .fastnoise import fbm

BLOCK = SIDE * CELL       # px
SAMPLES = BLOCK + 1
M = 8                     # cells of the plan kept around the block
PAD = 40                  # px around the block the lakes are shaped on
GATE_REACH = 24           # px: how far from the plan's crossing a gate looks for the lowest ground
CORNER = 8                # px: gates keep this far from a block's corners
BANK = 1.0                # m: the ground beside a river above its water
BANK_TOP = 1.5            # m: the most the sample beside a narrow river stands above its water (see _profile)
UNDER = 0.5               # m: a river's level under the ground it runs on
FILL = 0.2                # how much of a hollow on a river's way is water and sediment (the rest is cut out of its sill)
FILL_MOST = 1.5           # m: and at most this (more would stand the river on a levee through the hollow)
EASE = 1.0                # m/m: how fast the carving may depart from the block edge's
ROUTE_NOISE = 1.5         # m: noise on the ground rivers are routed on (flats get winding courses)
BEND_M = 2.5              # m: how far up its valley's side a river may wander from the lowest way (see _natural)
BENDS = ((9.0, 30.0), (3.5, 11.0))  # px: size and length of the bends of rivers in open ground
SHORE = 14.0              # m: how deep into a lake (in the plan) its ground may still stand above the water
FAN = 0.01                # m/m: how the sediment that fills a hollow falls away from the river running over it
HOLLOW_PX = 120           # px: a wider low stretch of a block edge is open ground
LEVEE = 0.15              # m/m: the same where the hollow is open to a side
DETAIL = 0.7              # how much of the ground's own roughness the sides of a cut valley keep
CREST_WIDTH = 90.0        # m: rivers at least this wide are seen from afar too (the block's v_ levels); narrower ones only fit
                          # the ground at full detail, so they are only in its w_ levels
NEAR_WATER = 40           # px: dry ground this close to water keeps the water's level (under the ground)
LAND_MARGIN = 2.0         # m: the level map stays this far under dry ground (SHORE_MARGIN right at the water)
SHORE_MARGIN = 0.3
LAKE_LABEL, SEA_LABEL = 1000, 2000000


def width_m(q):
    return np.clip(7.2 * np.sqrt(np.maximum(q, 0.0)), 4.0, 1600.0)


def depth_m(q):
    return np.clip(0.35 * np.maximum(q, 0.0) ** 0.36, 0.3, 12.0)


def _smooth(x):
    x = np.clip(x, 0.0, 1.0)
    return x * x * (3.0 - 2.0 * x)


# --- the plan around a block -----------------------------------------------------------------------------------------

def block_plan(plan: dict, edges: dict, ground: np.ndarray, bi: int, bj: int, size: float = 1.0, px: float = 30.0) -> dict:
    """What a block needs of its region's plan. edges: the region's four borders (drainage.region_edges); ground: the
    240 m ground of the block's cells with M cells around (PlanStore.ground_window). size: the rivers' width for their
    water (1 = natural): from here on every discharge is the one a natural river that wide has."""
    r = D.block_start(bi) - D.region_start(D.region_of(bi))
    c = D.block_start(bj) - D.region_start(D.region_of(bj))
    out = {"r": r, "c": c, "bi": bi, "bj": bj, "ground": ground}
    rows, cols = np.arange(r - M, r + SIDE + M), np.arange(c - M, c + SIDE + M)
    ok = (rows >= 0) & (rows < N), (cols >= 0) & (cols < N)
    ri, ci = np.clip(rows, 0, N - 1), np.clip(cols, 0, N - 1)
    inside = ok[0][:, None] & ok[1][None, :]
    for k in ("level", "q", "rcv", "lake", "kind", "sea", "qloc", "fill"):
        out[k] = plan[k][np.ix_(ri, ci)].copy()
    out["lake"][~inside] = -1
    out["kind"][~inside] = 0
    out["q"][~inside] = 0.0
    out["rcv"][~inside] = -1
    out["gates"] = [g for e in ("n", "s", "w", "e") for g in _edge_gates(plan, edges, r, c, e, bi, bj, size, px)]
    if size != 1.0:
        q = out["q"]
        out["q"] = np.where(q >= Q_MIN, np.maximum(q * size ** 2, Q_MIN), q).astype(q.dtype)
        out["qloc"] = out["qloc"] * np.float32(size ** 2)
    return out


def _edge_gates(plan, edges, r, c, side, bi, bj, size=1.0, px=30.0):
    """The rivers crossing one edge of the block at region cells (r, c), in order along it: dicts with the cells a -> b
    (block cells along the edge), into (this block?), q, lo, hi, and the gate's place t (px) with the range it may take."""
    horizontal = side in ("n", "s")
    line = (r if side == "n" else r + SIDE) if horizontal else (c if side == "w" else c + SIDE)
    start = c if horizontal else r
    found = []
    if 0 < line < N:
        for row, codes, d in ((line - 1, (3, 4, 5) if horizontal else (1, 2, 3), 1),
                              (line, (7, 0, 1) if horizontal else (5, 6, 7), -1)):
            cut = (row, slice(start, start + SIDE)) if horizontal else (slice(start, start + SIDE), row)
            rcv, q, lake, sea = plan["rcv"][cut], plan["q"][cut], plan["lake"], plan["sea"]
            for a in np.nonzero((q >= Q_MIN) & np.isin(rcv, codes) & ~sea[cut])[0]:
                di, dj = H.D8[int(rcv[a])]
                b = int(a) + (dj if horizontal else di)
                if b < 0 or b >= SIDE:
                    continue
                pa = (row, start + int(a)) if horizontal else (start + int(a), row)
                pb = (pa[0] + di, pa[1] + dj)
                if lake[pa] >= 0 and lake[pb] >= 0:
                    continue  # inside a lake
                lo, hi = float(plan["lo"][pa]), float(plan["hi"][pa])
                if not np.isfinite(lo) or not np.isfinite(hi):
                    lo = hi = float(plan["level"][pa])
                found.append((int(a), b, d, float(q[a]), lo, hi))
    else:
        for g in edges[side]["gates"]:
            a, b = int(g[0]) - start, int(g[1]) - start
            if 0 <= a < SIDE and 0 <= b < SIDE:
                found.append((a, b, int(g[2]), float(g[3]), float(g[4]), float(g[5])))
    found.sort()
    origin = (D.block_start(bj) if horizontal else D.block_start(bi))
    at = (D.block_start(bi + (side == "s")) if horizontal else D.block_start(bj + (side == "e")))
    centre = [int(round(4.0 * (f[0] + f[1]) + 3.5)) for f in found]
    out = []
    for k, (a, b, d, q, lo, hi) in enumerate(found):
        q = max(q * size ** 2, Q_MIN)
        corner = max(CORNER, int(np.ceil(_half_px(q, px))) + CORNER + 2)  # a wide river keeps its banks off the corners too
        t0 = max(centre[k] - GATE_REACH, corner)
        t1 = min(centre[k] + GATE_REACH, BLOCK - corner)
        if k > 0:
            t0 = max(t0, (centre[k - 1] + centre[k]) // 2 + 2)
        if k + 1 < len(found):
            t1 = min(t1, (centre[k] + centre[k + 1]) // 2 - 2)
        t = int(np.clip(centre[k], corner, BLOCK - corner))
        if t1 < t0:
            t0 = t1 = t
        into = (d > 0) == (side in ("n", "w"))
        cell = b if into else a
        out.append({"side": side, "into": into, "q": q, "lo": min(lo, hi), "hi": max(lo, hi), "t0": t0, "t1": t1,
                    "cell": {"n": (0, cell), "s": (SIDE - 1, cell), "w": (cell, 0), "e": (cell, SIDE - 1)}[side],
                    "key": f"{'h' if horizontal else 'v'}{at}_{origin + a}_{origin + b}_{d}"})
    return out


def _edge(a: np.ndarray, side: str) -> np.ndarray:
    return {"n": a[0], "s": a[-1], "w": a[:, 0], "e": a[:, -1]}[side]


def _at(side: str, t: int) -> tuple[int, int]:
    return {"n": (0, t), "s": (BLOCK, t), "w": (t, 0), "e": (t, BLOCK)}[side]


# --- kernels ---------------------------------------------------------------------------------------------------------

@njit(cache=True, nogil=True)
def _terminals(rcv, lake, sea, exits, m, side):
    """Where each cell of the block ends up: the index of an exit, LAKE_LABEL + its lake, SEA_LABEL, or -1."""
    di = np.array([-1, -1, 0, 1, 1, 1, 0, -1])
    dj = np.array([0, 1, 1, 1, 0, -1, -1, -1])
    out = np.full((side, side), -2, np.int32)
    stack = np.empty(side * side, np.int32)
    for i0 in range(side):
        for j0 in range(side):
            i, j, n = i0, j0, 0
            res = -1
            while True:
                if i < 0 or j < 0 or i >= side or j >= side:
                    res = -1
                    break
                if out[i, j] != -2:
                    res = out[i, j]
                    break
                if n >= stack.size:
                    break
                if sea[i + m, j + m]:
                    res = 2000000
                elif lake[i + m, j + m] >= 0:
                    res = 1000 + lake[i + m, j + m]
                elif exits[i, j] >= 0:
                    res = exits[i, j]
                stack[n] = i * side + j
                n += 1
                if res >= 0:
                    break
                k = rcv[i + m, j + m]
                if k < 0:
                    break
                i += di[k]
                j += dj[k]
            for k in range(n):
                out[stack[k] // side, stack[k] % side] = res
    return out


@njit(cache=True, nogil=True)
def _flood(R, seed, label):
    """Priority-flood from the seeds (seed = their level, NaN elsewhere), each only over the ground with its label."""
    h, w = R.shape
    size = h * w
    z = R.ravel()
    sd = seed.ravel()
    lab = label.ravel()
    F = np.full(size, np.inf, np.float32)
    par = np.full(size, -1, np.int32)
    order = np.empty(size, np.int32)
    K = np.empty(size, np.float32)
    I = np.empty(size, np.int32)
    n = 0
    m = 0
    for p in range(size):
        if sd[p] == sd[p]:
            F[p] = sd[p]
            n = _up(K, I, n, sd[p], p)
    while n > 0:
        p, n = _down(K, I, n)
        order[m] = p
        m += 1
        i = p // w
        j = p - i * w
        for a in range(max(i - 1, 0), min(i + 2, h)):
            for b in range(max(j - 1, 0), min(j + 2, w)):
                q = a * w + b
                if F[q] != np.inf or lab[q] != lab[p]:
                    continue
                F[q] = F[p] if F[p] > z[q] else z[q]
                par[q] = p
                n = _up(K, I, n, z[q], q)
    return F, par, order[:m]


@njit(cache=True, nogil=True)
def _courses(h, par, order, seed, src, src_q, src_cap, qloc, want, under, fill):
    """The rivers from the sources down: path mask, discharge and level (never rising downstream) per px, and the px
    each one ends at. want: discharge each end should get (NaN: what flows there)."""
    size = par.size
    z = h.ravel()
    sd = seed.ravel()
    ql = qloc.ravel()
    root = np.full(size, -1, np.int32)
    for n in range(order.size):
        p = order[n]
        root[p] = p if par[p] < 0 else root[par[p]]
    river = np.zeros(size, np.bool_)
    S = np.zeros(size)
    A = np.zeros(size)
    cap = np.full(size, np.inf)
    for k in range(src.size):
        p = src[k]
        if root[p] < 0:
            continue
        S[p] += src_q[k]
        cap[p] = min(cap[p], src_cap[k])
        while p >= 0 and not river[p]:
            river[p] = True
            p = par[p]
    for n in range(order.size - 1, -1, -1):
        p = order[n]
        A[p] += ql[p]
        if par[p] >= 0:
            S[par[p]] += S[p]
            A[par[p]] += A[p]
    q = np.zeros(size, np.float32)
    lev = np.full(size, np.nan, np.float32)
    low = np.full(size, np.inf)  # running minimum of the ground and of the entries' levels from upstream
    top = np.empty(size)
    for n in range(order.size):
        p = order[n]
        if not river[p]:
            continue
        s = 1.0
        w = want[root[p]]
        if w == w:
            s = min(max((w - S[root[p]]) / max(A[root[p]], 1e-9), 0.0), 20.0)
        q[p] = S[p] + s * A[p]
        top[p] = sd[p] if par[p] < 0 else max(top[par[p]], z[p] - under)
    for n in range(order.size - 1, -1, -1):
        p = order[n]
        if not river[p]:
            continue
        end = sd[root[p]]
        low[p] = min(low[p], min(z[p] - under, cap[p]))
        d = max(low[p], end)
        f = max(min(top[p], cap[p]), d)
        lev[p] = end if par[p] < 0 else d + min(fill * (f - d), FILL_MOST)
        r = par[p]
        if r >= 0:
            low[r] = min(low[r], low[p])
            cap[r] = min(cap[r], cap[p])
    return river, q, lev, root


@njit(cache=True, nogil=True)
def _valleys(B, level, river, tan, floor_px, px):
    """Ground no higher than a valley around every river px: a flat floor at its level, then sides of slope tan."""
    h, w = B.shape
    size = h * w
    b = B.ravel()
    lv = level.ravel()
    s = river.ravel()
    t = tan.ravel()
    fl = floor_px.ravel()
    V = np.full(size, np.inf, np.float32)
    own = np.full(size, -1, np.int32)
    K = np.empty(6 * size, np.float32)
    I = np.empty(6 * size, np.int32)
    n = 0
    for p in range(size):
        if s[p]:
            V[p] = lv[p]
            own[p] = p
            n = _up(K, I, n, lv[p], p)
    while n > 0:
        k = K[0]
        p, n = _down(K, I, n)
        if k > V[p]:
            continue
        c = own[p]
        ci = c // w
        cj = c - ci * w
        i = p // w
        j = p - i * w
        for a in range(max(i - 1, 0), min(i + 2, h)):
            for d in range(max(j - 1, 0), min(j + 2, w)):
                q = a * w + d
                r = np.sqrt(float((a - ci) * (a - ci) + (d - cj) * (d - cj)))
                x = max(0.0, r - fl[c])
                v = lv[c] + t[q] * px * (x + 0.8 * max(0.0, x - 20.0))
                if v < V[q] - 0.01 and v < b[q] and n < K.size:
                    V[q] = v
                    own[q] = c
                    n = _up(K, I, n, v, q)
    return V.reshape(B.shape)


@njit(cache=True, nogil=True)
def _downhill(lev, par, order, river):
    for n in range(order.size - 1, -1, -1):
        p = order[n]
        r = par[p]
        if river[p] and r >= 0 and lev[r] > lev[p]:
            lev[r] = lev[p]


# --- lakes -----------------------------------------------------------------------------------------------------------

def _bilinear(v: np.ndarray, rows: np.ndarray, cols: np.ndarray) -> np.ndarray:
    """Cell values (with M cells around the block) at block px rows x cols."""
    fi = (rows - 3.5) / CELL + M
    fj = (cols - 3.5) / CELL + M
    i = np.clip(np.floor(fi).astype(np.int64), 0, v.shape[0] - 2)
    j = np.clip(np.floor(fj).astype(np.int64), 0, v.shape[1] - 2)
    ti, tj = np.clip(fi - i, 0, 1)[:, None].astype(np.float32), np.clip(fj - j, 0, 1)[None, :].astype(np.float32)
    v = v.astype(np.float32)
    a = v[i] * (1 - ti) + v[i + 1] * ti
    return a[:, j] * (1 - tj) + a[:, j + 1] * tj


def fill_hollows(h: np.ndarray, bp: dict, px: float):
    """Ground (in place) no lower than the plan's water level in the hollows the plan neither drained nor made a lake:
    sediment fills them. A function of the sample, like the lakes; the fill dips to nothing at the region's border,
    where the neighbour knows another plan."""
    G = bp["ground"]
    n = np.arange(-M, SIDE + M)
    i, j = bp["r"] + n, bp["c"] + n
    rim = np.minimum(np.minimum(i, N - 1 - i)[:, None], np.minimum(j, N - 1 - j)[None, :]) - 2.0
    F = bp["level"] - 0.06 * CELL * px * np.clip(24.0 - rim, 0.0, None)
    hollow = bp["fill"] & (F > G + 0.5) & (rim > 0)
    if not hollow.any():
        return
    dist, (ii, jj) = ndimage.distance_transform_edt(~hollow, return_indices=True)
    f = np.where(hollow, np.clip(F - G, 1.0, 10.0), -np.clip(G - F[ii, jj], 2.0, 10.0))
    r = np.arange(SAMPLES, dtype=np.float64)
    inside = _bilinear(np.where(dist > 3.5, -10.0, f), r, r) > 0.0
    top = _bilinear(F[ii, jj], r, r)
    h[inside] = np.maximum(h, top)[inside]


def shape_lakes(h: np.ndarray, bp: dict, px: float):
    """The lakes' beds and shores in the block's ground (in place). Returns (level per px, NaN = no lake; frozen mask;
    how far inside a lake's shore each px is, in metres of depth of the plan)."""
    lake = bp["lake"] >= 0
    level = np.full(h.shape, np.nan, np.float32)
    frozen = np.zeros(h.shape, dtype=bool)
    if not lake.any():
        return level, frozen, np.full(h.shape, -30.0, np.float32)
    dist, (ii, jj) = ndimage.distance_transform_edt(~lake, return_indices=True)
    near = bp["level"][ii, jj]
    G = bp["ground"]
    phi = np.where(lake, np.clip(near - G, 0.5, 30.0), -np.clip(G - near, 0.5, 30.0))
    phi = ndimage.gaussian_filter(np.where(dist > 3.5, -30.0, phi), 0.8, truncate=2.6)
    span = np.arange(-PAD, SAMPLES + PAD, dtype=np.float64)
    f = _bilinear(phi, span, span)
    cell = np.clip(np.floor_divide(span, CELL).astype(np.int64) + M, 0, G.shape[0] - 1)
    lvl = near[np.ix_(cell, cell)]
    ice = (bp["kind"][ii, jj] == D.FROZEN)[np.ix_(cell, cell)]
    inside = f > 0.0
    d = ndimage.distance_transform_edt(~inside) if inside.any() else np.full(f.shape, 1e9)
    core = (slice(PAD, PAD + SAMPLES), slice(PAD, PAD + SAMPLES))
    f, lvl, ice, inside, d = f[core], lvl[core], ice[core], inside[core], d[core]
    # headlands: near the shore the block's own ground stays where it stands above the water, lower the further in
    cape = inside & ~ice & (f < SHORE) & (h > lvl + 0.5)
    h[cape] = np.minimum(h, lvl + 0.3 + 8.0 * (SHORE - f))[cape]
    cape &= h > lvl + 0.5
    inside &= ~cape
    wet = inside & ~ice
    h[wet] = np.minimum(h[wet], (lvl - np.maximum(0.5, 0.3 * f))[wet])
    h[inside & ice] = lvl[inside & ice]
    shore = ~inside & ~cape & (d < 24.0)
    rim = lvl + 0.3 + np.minimum(0.15 * -f, 1.5) - 0.35 * px * np.maximum(d - 8.0, 0.0)
    h[shore] = np.maximum(h[shore], rim[shore])
    level[inside] = lvl[inside]
    frozen[inside & ice] = True
    return level, frozen, f


def lakes_on_grid(h: np.ndarray, bp: dict, step: int):
    """The lakes' beds on a grid of every step-th sample of a block (the far tiles), in place."""
    lake = bp["lake"] >= 0
    if not lake.any():
        return
    r = np.arange(h.shape[0], dtype=np.float64) * step
    _, (ii, jj) = ndimage.distance_transform_edt(~lake, return_indices=True)
    c = np.clip(r.astype(np.int64) // CELL + M, 0, lake.shape[0] - 1)
    inside = _bilinear(lake.astype(np.float32), r, r) > 0.5
    level = bp["level"][ii, jj][np.ix_(c, c)]
    ice = (bp["kind"][ii, jj] == D.FROZEN)[np.ix_(c, c)]
    h[inside] = np.where(ice, level, np.minimum(h, level - 1.0))[inside]


# --- courses ---------------------------------------------------------------------------------------------------------

def _relax(yi, yj, down, up, fixed, n):
    """Smooths the rivers' samples along their rivers, n times, in place."""
    for _ in range(n):
        for y in (yi, yj):
            m = 0.5 * y + 0.25 * (y[np.maximum(down, 0)] + y[np.maximum(up, 0)])
            y[~fixed] = m[~fixed]


def _natural(par, river, q, src, start, route, seed, bp, px):
    """The rivers' courses redrawn without the grid's eight directions: they are smoothed, then every sample moves with
    slow fields of noise (bends, the same for all rivers near: they do not cross) as far as the ground beside it lets it
    (BEND_M of height), and the lines are drawn again sample by sample. Sources, ends and the strip along the block's
    edges stay. Returns (par, order, river, q) of the new courses; the sources keep their samples."""
    idx = np.nonzero(river)[0]
    at = np.full(river.size, -1, np.int64)
    at[idx] = np.arange(idx.size)
    i, j = (idx // SAMPLES).astype(np.float64), (idx % SAMPLES).astype(np.float64)
    down = np.where(par[idx] >= 0, at[np.maximum(par[idx], 0)], -1)
    has = down >= 0
    up = np.full(idx.size, -1, np.int64)  # the largest river coming in
    k = np.nonzero(has)[0]
    k = k[np.argsort(q[idx[k]], kind="stable")]
    up[down[k]] = k
    fixed = (down < 0) | (up < 0)
    yi, yj = i.copy(), j.copy()
    _relax(yi, yj, down, up, fixed, 16)
    # how far each may go: only the slope across the river counts (down a plain slope it may take any way)
    low = ndimage.gaussian_filter(route, 2.0)
    gi, gj = (a.ravel()[idx] for a in np.gradient(low, px))
    ti, tj = (y[np.maximum(down, 0)] - y[np.maximum(up, 0)] for y in (yi, yj))
    across = np.abs(gi * tj - gj * ti) / np.maximum(np.hypot(ti, tj), 1e-6)
    reach = np.minimum(BEND_M / np.maximum(across * px, 1e-3), 8.0)
    rim = np.minimum(np.minimum(i, BLOCK - i), np.minimum(j, BLOCK - j))
    reach *= _smooth((rim - np.maximum(8.0, _half_px(q[idx], px) + 4.0)) / 24.0)
    reach[fixed] = 0.0
    # reach falls to nothing towards the fixed places, so a river does not jump there
    for _ in range(12):
        n = np.minimum(np.where(has, reach[down], 0.0), np.where(up >= 0, reach[up], 0.0)) + 0.6
        reach = np.minimum(reach, n)
    gx, gy = yj + BLOCK * bp["bj"], yi + BLOCK * bp["bi"]
    di, dj = (sum(a * fbm(gx / l, gy / l, seed, 851 + k + n, 1) for n, (a, l) in enumerate(BENDS)) for k in (0, 10))
    yi += di * np.minimum(1.0, reach / 4.0)
    yj += dj * np.minimum(1.0, reach / 4.0)
    _relax(yi, yj, down, up, fixed, 2)
    r = np.hypot(yi - i, yj - j)
    f = np.minimum(1.0, np.maximum(reach, 0.75 * (rim > 8.0)) / np.maximum(r, 1e-6))
    yi, yj = i + f * (yi - i), j + f * (yj - j)
    _relax(yi, yj, down, up, fixed | (rim <= 8.0), 1)
    return _redraw(par, at, yi, yj, q, src[np.argsort(-q[src], kind="stable")], river, np.isfinite(start).ravel())


@njit(cache=True, nogil=True)
def _redraw(par, at, yi, yj, q, src, river, end):
    """Draws the moved rivers, the largest first, each until it meets one that is there or ends. A loop is cut off."""
    n = SAMPLES
    par2 = np.full(par.size, -1, np.int32)
    q2 = np.zeros(par.size, np.float32)
    riv2 = np.zeros(par.size, np.bool_)
    order = np.empty(par.size, np.int32)
    m = 0
    line = np.empty(par.size, np.int32)
    place = np.full(par.size, -1, np.int32)
    for s in src:
        if not river[s] or riv2[s]:
            continue
        c = 0
        line[0] = s
        place[s] = 0
        q2[s] = q[s]
        c = 1
        p = s
        met = False
        while par[p] >= 0 and not met:
            r = par[p]
            a, b = at[p], at[r]
            steps = int(np.ceil(4.0 * max(abs(yi[b] - yi[a]), abs(yj[b] - yj[a])))) + 1
            for t in range(1, steps + 1):
                ti = int(np.round(yi[a] + (yi[b] - yi[a]) * t / steps))
                tj = int(np.round(yj[a] + (yj[b] - yj[a]) * t / steps))
                while True:  # one sample at a time
                    l = line[c - 1]
                    li, lj = l // n, l % n
                    if li == ti and lj == tj:
                        break
                    li += (ti > li) - (ti < li)
                    lj += (tj > lj) - (tj < lj)
                    x = li * n + lj
                    if place[x] >= 0:  # came back to its own way
                        for k in range(place[x] + 1, c):
                            place[line[k]] = -1
                        c = place[x] + 1
                        continue
                    line[c] = x
                    if not riv2[x]:
                        q2[x] = q[r]
                    c += 1
                    if riv2[x] or (end[x] and x != s):
                        met = True
                        break
                    place[x] = c - 1
                if met:
                    break
            p = r
        for k in range(c):
            place[line[k]] = -1
        # corners of three samples become a diagonal
        w = 1
        for k in range(1, c):
            if k + 1 < c and w > 1:
                u, v = line[w - 1], line[k + 1]
                if abs(u // n - v // n) <= 1 and abs(u % n - v % n) <= 1:
                    continue
            line[w] = line[k]
            w += 1
        c = w
        last = line[c - 1]
        for k in range(c - 1, -1, -1):
            x = line[k]
            if riv2[x]:
                continue
            riv2[x] = True
            par2[x] = -1 if k == c - 1 else line[k + 1]
            order[m] = x
            m += 1
        if c >= 2 and q[p] > 0 and not met:
            q2[last] = q[p]
    return par2, order[:m].copy(), riv2, q2


# --- a block ---------------------------------------------------------------------------------------------------------

def _line(p0, p1):
    n = max(abs(p1[0] - p0[0]), abs(p1[1] - p0[1]), 1)
    k = np.arange(n + 1) / n
    return np.round(p0[0] + (p1[0] - p0[0]) * k).astype(int), np.round(p0[1] + (p1[1] - p0[1]) * k).astype(int)


def _spread(label, term, bp, seed):
    """The cells' ends over the block's px: borders between them wander (cells are squares, rivers along them would be
    stairs), and the plan's own rivers keep a connected way through their cells."""
    k = np.arange(BLOCK)
    x = ((k + BLOCK * bp["bj"]) / 14.0)[None, :] * np.ones((BLOCK, 1))
    y = ((k + BLOCK * bp["bi"]) / 14.0)[:, None] * np.ones((1, BLOCK))
    i = np.clip((k[:, None] + 9.0 * fbm(x, y, seed, 841, 2)) // CELL, 0, SIDE - 1).astype(np.int64)
    j = np.clip((k[None, :] + 9.0 * fbm(x, y, seed, 842, 2)) // CELL, 0, SIDE - 1).astype(np.int64)
    label[:BLOCK, :BLOCK] = term[i, j]
    core = (slice(M, M + SIDE), slice(M, M + SIDE))
    a, b = np.nonzero((bp["q"][core] >= Q_MIN) & (term >= 0) & (bp["rcv"][core] >= 0))
    if a.size == 0:
        return
    d = np.array(H.D8)[bp["rcv"][core][a, b]]
    ok = (a + d[:, 0] >= 0) & (a + d[:, 0] < SIDE) & (b + d[:, 1] >= 0) & (b + d[:, 1] < SIDE)
    a, b, d = a[ok], b[ok], d[ok]
    t = np.arange(CELL + 1)
    r = (a * CELL + CELL // 2)[:, None] + d[:, :1] * t
    c = (b * CELL + CELL // 2)[:, None] + d[:, 1:] * t
    v = np.broadcast_to(term[a, b][:, None], r.shape)
    for di, dj in ((0, 1), (1, 0), (0, -1), (-1, 0), (0, 0)):
        label[np.clip(r + di, 0, BLOCK - 1), np.clip(c + dj, 0, BLOCK - 1)] = v


def carve(h: np.ndarray, bp: dict, store, px: float, seed: int) -> dict:
    """Rivers and lakes into a block's ground (SAMPLES^2, m, before the vertical exaggeration). store: GateStore.

    Returns height, lakes (level per px, NaN elsewhere, frozen ones left out), river (level per px of the rivers of
    CREST_WIDTH and more, NaN elsewhere), rivers (the same of all rivers), inland (ground below sea level the sea does not reach), lines (the rivers for the game's mesh: arrays
    of (row, col, level, width m), downstream), info."""
    g = np.ascontiguousarray(h.astype(np.float32, copy=True))
    fill_hollows(g, bp, px)
    lake_level, frozen, shore = shape_lakes(g, bp, px)
    ground = g.copy()  # the ground the rivers find
    info = {"gates": len(bp["gates"]), "rivers": 0, "riverPx": 0, "lakePx": int(np.isfinite(lake_level).sum())}
    sea_c = ndimage.binary_dilation(bp["sea"], np.ones((3, 3)))
    cell = np.arange(SAMPLES) // CELL + M
    sea = sea_c[np.ix_(cell, cell)] & (g < 0.0)

    # gates
    gates = bp["gates"]
    for k in gates:
        kept = store.get(k["key"]) if store is not None else None
        if kept is None:
            line = _edge(ground, k["side"])[k["t0"]:k["t1"] + 1]
            t = int(np.argmin(line))
            lvl = float(np.clip(float(line[t]) - UNDER, k["lo"], k["hi"]))
            t += k["t0"]
            kept = store.put(k["key"], t, lvl) if store is not None else (t, lvl)
        k["t"], k["level"] = kept
        k["px"] = _at(k["side"], k["t"])

    # which exit the plan drains every px to
    exits = np.full((SIDE, SIDE), -1, dtype=np.int32)
    outs = [k for k in gates if not k["into"]]
    in_core = (slice(M, M + SIDE), slice(M, M + SIDE))
    for n, k in enumerate(outs):
        if bp["lake"][in_core][k["cell"]] < 0:
            exits[k["cell"]] = n
    term = _terminals(bp["rcv"], bp["lake"], bp["sea"], exits, M, SIDE)
    label = np.full((SAMPLES, SAMPLES), -1, dtype=np.int32)
    _spread(label, term, bp, seed)
    # rivers come near the block's edges only at its gates, straight across
    label[:4, :] = label[:, :4] = label[BLOCK - 3:, :] = label[:, BLOCK - 3:] = -1
    ids = {"n": (1, 0), "s": (-1, 0), "w": (0, 1), "e": (0, -1)}
    corridor = np.zeros(label.shape, dtype=bool)
    free = np.zeros(label.shape, dtype=bool)  # ground no river of the plan needs
    free[:BLOCK, :BLOCK] = np.repeat(np.repeat(bp["q"][in_core] < Q_MIN, CELL, 0), CELL, 1)
    for k in sorted(gates, key=lambda k: k["q"]):  # room to reach the cell without hugging the edge
        want = k["label"] = outs.index(k) if not k["into"] else int(term[k["cell"]])
        if want < 0:
            continue
        mid = k["cell"][k["side"] in ("n", "s")] * CELL + 4
        a, b = max(min(mid, k["t"]) - 6, 1), min(max(mid, k["t"]) + 7, BLOCK)
        box = {"n": np.s_[4:25, a:b], "s": np.s_[BLOCK - 24:BLOCK - 3, a:b],
               "w": np.s_[a:b, 4:25], "e": np.s_[a:b, BLOCK - 24:BLOCK - 3]}[k["side"]]
        own = free[box]
        label[box][own] = want
    for k in gates:
        want = k["label"]
        if want < 0:
            continue
        i, j = k["px"]
        di, dj = ids[k["side"]]
        foot = (i + 6 * di, j + 6 * dj)
        mid = (k["cell"][0] * CELL + 4, k["cell"][1] * CELL + 4)
        k["end"] = mid
        for a, b in ((k["px"], foot), (foot, mid)):
            r, c = _line(a, b)
            for da, db in ((0, 0), (di, dj), (dj, di), (-dj, -di)):
                rr, cc = np.clip(r + da, 0, BLOCK), np.clip(c + db, 0, BLOCK)
                inner = (rr > 0) & (rr < BLOCK) & (cc > 0) & (cc < BLOCK)
                label[rr[inner], cc[inner]] = want
                corridor[rr[inner], cc[inner]] = True
        label[k["px"]] = want

    # the sources: entering rivers, lakes' outlets, heads
    q_c, rcv, lake_c = bp["q"], bp["rcv"], bp["lake"]
    src, src_q, src_cap = [], [], []
    fed = np.zeros((SIDE, SIDE), dtype=bool)
    for k in gates:
        if k["label"] < 0:
            continue
        if k["into"]:
            src.append(k["px"][0] * SAMPLES + k["px"][1])
            src_q.append(k["q"])
            src_cap.append(k["level"])
            fed[k["cell"]] = True
        elif lake_c[in_core][k["cell"]] >= 0:  # straight out of a lake
            src.append(k["end"][0] * SAMPLES + k["end"][1])
            src_q.append(k["q"])
            src_cap.append(float(bp["level"][in_core][k["cell"]]))
    river_c = (q_c >= Q_MIN) & ~bp["sea"]
    noise = fbm((np.arange(SAMPLES) + BLOCK * bp["bj"])[None, :] / 24.0 * np.ones((SAMPLES, 1)),
                (np.arange(SAMPLES) + BLOCK * bp["bi"])[:, None] / 24.0 * np.ones((1, SAMPLES)), seed, 811, 3)
    r = np.arange(SAMPLES)
    rim = np.minimum(np.minimum(r, BLOCK - r)[:, None], np.minimum(r, BLOCK - r)[None, :])
    route = ground + ROUTE_NOISE * noise.astype(np.float32)
    widest = float(_half_px(max([k["q"] for k in gates] + [float(q_c[river_c].max(initial=0.0))]), px))
    strip = max(20.0, 2.0 * widest + 8.0)  # the strip along the edges rivers keep out of: the widest has to fit beside it
    route += np.where(corridor, 0.0, 40.0 * np.clip(1.0 - rim / strip, 0.0, 1.0) ** 2).astype(np.float32)
    route = np.ascontiguousarray(route.astype(np.float32))
    ups = np.zeros((SIDE, SIDE), dtype=bool)
    for i, j in zip(*np.nonzero(river_c)):
        k = int(rcv[i, j])
        if k < 0:
            continue
        a, b = i + H.D8[k][0] - M, j + H.D8[k][1] - M
        if not (0 <= a < SIDE and 0 <= b < SIDE) or term[a, b] < 0:
            continue
        if lake_c[i, j] >= 0:
            if lake_c[a + M, b + M] < 0 and M <= i < M + SIDE and M <= j < M + SIDE and not bp["sea"][a + M, b + M]:
                sl = (slice(a * CELL, a * CELL + CELL), slice(b * CELL, b * CELL + CELL))
                f = np.where(label[sl] == term[a, b], shore[sl], -np.inf)
                p = np.unravel_index(int(np.argmax(f)), f.shape)
                if np.isfinite(f[p]):
                    src.append((a * CELL + p[0]) * SAMPLES + b * CELL + p[1])
                    src_q.append(float(q_c[i, j]))
                    src_cap.append(float(bp["level"][i, j]))
                    fed[a, b] = True
        elif M <= i < M + SIDE and M <= j < M + SIDE:
            ups[a, b] = True
    heads = river_c[in_core] & (lake_c[in_core] < 0) & ~ups & ~fed & (term >= 0)
    for a, b in zip(*np.nonzero(heads)):
        sl = (slice(a * CELL, a * CELL + CELL), slice(b * CELL, b * CELL + CELL))
        f = np.where(label[sl] == term[a, b], route[sl], np.inf)
        p = np.unravel_index(int(np.argmin(f)), f.shape)
        if np.isfinite(f[p]):
            src.append((a * CELL + p[0]) * SAMPLES + b * CELL + p[1])
            src_q.append(float(q_c[in_core][a, b]))
            src_cap.append(np.inf)

    lines = []
    river_level = np.full(g.shape, np.nan, np.float32)
    all_level = river_level.copy()
    slope = _slope(bp["ground"], px)
    tan = _wall(slope, bp, seed)
    cuts = _edge_cuts(ground, gates, tan, slope, px)
    drawn = False
    if src:
        start = np.full(g.shape, np.nan, np.float32)
        want = np.full(g.size, np.nan)
        lake_px = np.isfinite(lake_level) & (label >= LAKE_LABEL) & (label < SEA_LABEL)
        start[lake_px] = lake_level[lake_px]
        start[sea & (label == SEA_LABEL)] = 0.0
        for n, k in enumerate(outs):
            start[k["px"]] = k["level"]
            want[k["px"][0] * SAMPLES + k["px"][1]] = k["q"]
        _, par, order = _flood(route, start, label)
        ql = np.full(g.shape, 0.0)
        ql[:BLOCK, :BLOCK] = np.repeat(np.repeat(bp["qloc"][in_core], CELL, 0), CELL, 1) / CELL ** 2
        src_a = np.array(src, dtype=np.int64)
        river, q, lev, root = _courses(ground, par, order, start, src_a, np.array(src_q), np.array(src_cap), ql, want,
                                       UNDER, FILL)
        missing = [k for k in outs if k["label"] >= 0 and "end" in k and not river[k["px"][0] * SAMPLES + k["px"][1]]]
        if missing:  # its water comes from a cell the gate moved away from
            src += [k["end"][0] * SAMPLES + k["end"][1] for k in missing]
            src_q += [k["q"] for k in missing]
            src_cap += [np.inf] * len(missing)
            src_a = np.array(src, dtype=np.int64)
            river, q, lev, root = _courses(ground, par, order, start, src_a, np.array(src_q), np.array(src_cap), ql,
                                           want, UNDER, FILL)
        drawn = bool(river.any())  # every spring may have been dropped (all in a lake): nothing to shape then
    if drawn:
        par, order, river, q = _natural(par, river, q, src_a, start, route, seed, bp, px)
        # the levels along the new courses; the discharges are those the rivers had
        lev, root = _courses(ground, par, order, start, src_a, np.array(src_q), np.array(src_cap), np.zeros(g.shape),
                             np.full(g.size, np.nan), UNDER, FILL)[2:]
        for k in gates:  # exact on the edge, whatever the block made of it
            p = k["px"][0] * SAMPLES + k["px"][1]
            if river[p]:
                lev[p], q[p] = k["level"], k["q"]
        g, beside = _shape_rivers(ground, river, q, lev, par, order, root, start, slope, tan, cuts, rim, px, gates)
        lev2 = lev.reshape(g.shape)
        riv = river.reshape(g.shape)
        info["riverPx"] = int(river.sum())
        widths = width_m(q).reshape(g.shape)
        for which, out in ((riv & (widths >= CREST_WIDTH), river_level), (riv, all_level)):
            if not which.any():
                continue
            d, (ii, jj) = ndimage.distance_transform_edt(~which, return_indices=True)
            w = lev2[ii, jj]
            near = (d <= np.maximum(widths[ii, jj] / 2.0 / px, 1.0)) & (g < w)
            out[near] = w[near]
        # Beside a narrow river its level goes on to the first bank samples (the water meets the ground between them).
        wet = np.isfinite(beside) & ~np.isfinite(river_level)
        all_level[wet] = beside[wet]
        lines = _polylines(src_a, river, par, q, lev)
        info["rivers"] = len(lines)
        info["cutM"] = round(float(np.nanmax((ground.ravel() - lev)[river])), 1) if river.any() else 0.0
    else:
        g = _apply_cuts(ground, np.zeros_like(ground), cuts, rim)
    if np.isfinite(lake_level).any():
        lake_level[frozen] = np.nan
        dry = np.isfinite(lake_level) & (g >= lake_level)
        lake_level[dry] = np.nan
    return {"height": g, "lakes": lake_level, "river": river_level, "rivers": all_level, "inland": (g < 0.0) & ~sea, "lines": lines,
            "info": info}


def _slope(ground, px):
    """Slope (m/m) of the 240 m ground at every px."""
    s = ndimage.gaussian_filter(ground.astype(np.float64), 1.0, truncate=3.0)
    gi, gj = np.gradient(s, CELL * px)
    r = np.arange(SAMPLES, dtype=np.float64)
    return _bilinear(np.hypot(gi, gj), r, r)


def _wall(slope, bp, seed):
    """Slope of the valley sides a cut opens: steeper in steep country, varied along the valley."""
    k = np.arange(SAMPLES) / 50.0
    n = fbm((k + BLOCK / 50.0 * bp["bj"])[None, :] * np.ones((SAMPLES, 1)),
            (k + BLOCK / 50.0 * bp["bi"])[:, None] * np.ones((1, SAMPLES)), seed, 823, 4)
    return (np.clip(0.25 + 1.2 * slope, 0.30, 1.00) * np.clip(1.0 + 0.5 * n, 0.65, 1.5)).astype(np.float32)


def _rise(d, tan, px):
    """Height of a valley's side d px from its floor: steeper again from 20 px on (a cut does not shave a mountain)."""
    d = np.maximum(d, 0.0)
    return tan * px * (d + 0.8 * np.maximum(d - 20.0, 0.0))


def _fall(d, px):
    """How far a bank raised across low ground has come down d px from the river: gently, then steeper and steeper (a
    river along the top of a cliff does not raise the country below it)."""
    d = np.maximum(d, 0.0)
    return px * (LEVEE * d + 0.02 * d * d)


def _half_px(q, px):
    return width_m(q) / 2.0 / px


def _floor_px(q, slope, px):
    """Half width (px) of a valley's floor: the river and its banks, more on gentle ground."""
    q = np.maximum(q, 0.0)
    return np.clip(np.maximum(_half_px(q, px), 0.5) + 1.0 + 0.2 * np.clip(1.0 - slope / 0.15, 0.0, 1.0) * np.sqrt(q),
                   1.5, 40.0)


def _profile(d, half, depth):
    """The ground d px from a river's middle line, against the water's level: -depth under it, and such a height at the
    first samples beyond that the straight ground between two samples comes out of the water half the river's width from
    the line (one sample every 30 m cannot draw a 10 m bed, but it can draw the two slopes that meet in it). NaN from the
    first sample that is all bank. Streams under ~10 m come out somewhat wider: BANK_TOP keeps their banks low."""
    d = np.asarray(d, dtype=np.float64)
    before = np.maximum(d - 1.0, 0.0)
    b = depth * (d - half) / np.maximum(half - before, 0.05)
    return np.where(d < half + 1.0, np.clip(b, -depth, BANK_TOP), np.nan)


@njit(cache=True, nogil=True)
def _line_dist(river, par, level, d, at, n):
    """Lowers d (px to the nearest river sample) to the distance from the rivers' lines, within 2 px of them, and sets
    at (the water's level at that sample) to the level there."""
    for p in range(river.size):
        q = par[p]
        if not river[p] or q < 0 or not river[q]:
            continue
        i0, j0, i1, j1 = p // n, p % n, q // n, q % n
        di, dj = i1 - i0, j1 - j0
        l2 = di * di + dj * dj
        for i in range(max(min(i0, i1) - 2, 0), min(max(i0, i1) + 3, n)):
            for j in range(max(min(j0, j1) - 2, 0), min(max(j0, j1) + 3, n)):
                f = ((i - i0) * di + (j - j0) * dj) / l2
                f = min(max(f, 0.0), 1.0)
                e = np.sqrt((i - i0 - f * di) ** 2 + (j - j0 - f * dj) ** 2)
                if e < d[i, j]:
                    d[i, j] = e
                    at[i, j] = level[p] + (level[q] - level[p]) * f


@njit(cache=True, nogil=True)
def _corners(river, par, g, level, depth, n):
    """Steps of a river that run north-west - south-east cross the edge the game's ground is folded along (Unity splits
    each square from its south-west to its north-east corner): the two banks would stand there as a dam. The north-east
    corner becomes part of the bed and the other one is lowered until the fold between them is under water. (Always the
    same corner, so a river running that way for long keeps straight sides.) Lowers g."""
    for p in range(river.size):
        q = par[p]
        if not river[p] or q < 0 or not river[q]:
            continue
        i0, j0, i1, j1 = p // n, p % n, q // n, q % n
        if (i1 - i0) * (j1 - j0) != 1:
            continue
        mid = 0.5 * (level[p] + level[q])
        a, b = (min(i0, i1), max(j0, j1)), (max(i0, i1), min(j0, j1))
        if 0.5 * (g[a] + g[b]) <= mid - 0.1:
            continue
        g[a] = min(g[a], min(level[p], level[q]) - min(depth[p], depth[q]))
        g[b] = min(g[b], 2.0 * (mid - 0.1) - g[a])


@njit(cache=True, nogil=True)
def _wide_beds(river, half, level, depth, out, n):
    """The bed (m) of the rivers more than 2 samples wide, over their whole width: the lowest where two meet."""
    for p in range(river.size):
        if not river[p] or half[p] < 1.0:
            continue
        r = half[p]
        k = int(r)
        i0, j0 = p // n, p % n
        for i in range(max(i0 - k, 0), min(i0 + k + 1, n)):
            for j in range(max(j0 - k, 0), min(j0 + k + 1, n)):
                e = np.sqrt((i - i0) ** 2 + (j - j0) ** 2)
                if e > r:
                    continue
                z = level[p] - depth[p] * min(1.0, 0.35 + (r - e) / 1.5)
                if not out[i, j] <= z:
                    out[i, j] = z


def _edge_cuts(ground, gates, tan, slope, px):
    """Per edge, how much its line is lowered (+) or raised (-): the valleys of its gates in cross-section."""
    out = {}
    t = np.arange(SAMPLES, dtype=np.float64)
    for side in ("n", "s", "w", "e"):
        h = _edge(ground, side).astype(np.float64)
        new = h.copy()
        mine = [k for k in gates if k["side"] == side]
        tn = _edge(tan, side)
        sl = _edge(slope, side)
        for k in mine:
            d = np.abs(t - k["t"])
            fl = float(_floor_px(k["q"], sl[k["t"]], px))
            new = np.minimum(new, k["level"] + BANK + _rise(d - fl, tn, px))
        most = np.full(SAMPLES, np.inf)  # raising ground for one river never buries another's valley
        for k in mine:
            d = np.abs(t - k["t"])
            most = np.minimum(most, k["level"] + BANK + _rise(d - float(_floor_px(k["q"], sl[k["t"]], px)), tn, px))
        for k in mine:  # a hollow the river runs over is filled up to it
            a = b = k["t"]
            while a > 0 and new[a - 1] < k["level"] + BANK:
                a -= 1
            while b < BLOCK and new[b + 1] < k["level"] + BANK:
                b += 1
            if b - a > HOLLOW_PX or a == 0 or b == BLOCK:
                continue  # open ground, not a hollow
            d = np.abs(t - k["t"])
            in_it = (t >= a) & (t <= b)
            new[in_it] = np.maximum(new, np.minimum(k["level"] + BANK - FAN * px * d, most))[in_it]
        for k in mine:
            d = np.abs(t - k["t"])
            reach = max(float(_half_px(k["q"], px)), 0.5) + 1.5
            new = np.maximum(new, np.minimum(k["level"] + BANK - _fall(d - reach, px), most))
        beds = np.full(SAMPLES, np.inf)
        for k in mine:
            d = np.abs(t - k["t"])
            b = _profile(d, float(_half_px(k["q"], px)), float(depth_m(k["q"])))
            near = np.isfinite(b)
            new[near] = k["level"] + b[near]
            beds[near & (b < 0.0)] = np.minimum(beds, k["level"] + b)[near & (b < 0.0)]
        new = np.minimum(new, beds)
        ease = _smooth(np.minimum(t, BLOCK - t) / CORNER)  # nothing at the corners, which four blocks share
        out[side] = ((h - new) * ease).astype(np.float32)
    return out


def _apply_cuts(ground, cut, cuts, rim, bed=None):
    """ground - cut, with the cut eased into the edges' own; bed: a mask whose cut is kept inside the block."""
    r = np.arange(SAMPLES, dtype=np.float32)
    most = np.full(ground.shape, np.inf, np.float32)
    least = np.full(ground.shape, -np.inf, np.float32)
    lift = np.full(ground.shape, np.inf, np.float32)
    raised = np.zeros(ground.shape, np.float32)
    step = _apply_cuts.step
    for side, e in cuts.items():
        along = e[None, :] if side in ("n", "s") else e[:, None]
        dist = {"n": r[:, None], "s": BLOCK - r[:, None], "w": r[None, :], "e": BLOCK - r[None, :]}[side] * step
        most = np.minimum(most, np.maximum(along, 0.0) + dist)
        least = np.maximum(least, np.maximum(along, 0.0) - dist)
        lift = np.minimum(lift, np.maximum(-along, 0.0) + 0.3 * dist)
        raised = np.maximum(raised, np.maximum(-along, 0.0) - _fall(dist / step, step))
    out = np.clip(cut, np.maximum(least, -np.inf), most)
    out = np.maximum(out, -lift)
    out = np.where(raised > 0.0, np.minimum(out, -raised), out)
    if bed is not None:
        out = np.where(bed, cut, out)
    g = ground - out
    for side, e in cuts.items():
        _edge(g, side)[:] = _edge(ground, side) - e
    return g.astype(np.float32)


_apply_cuts.step = 30.0


def _shape_rivers(ground, river, q, lev, par, order, root, start, slope, tan, cuts, rim, px, gates):
    """The ground with its rivers: valleys where they are cut in, banks, beds. Lowers lev where a river runs out into a
    deeper valley than its own."""
    shape = ground.shape
    riv = river.reshape(shape)
    Q = np.where(riv, q.reshape(shape), 0.0)
    level = np.where(riv, lev.reshape(shape) + BANK, 0.0).astype(np.float32)
    fl = _floor_px(Q, slope, px).astype(np.float32)
    V = _valleys(ground, level, riv, tan, fl, px)
    end = start.ravel()[np.maximum(root, 0)]
    low = np.where(river, np.minimum(lev, V.ravel() - BANK), lev)
    _downhill(low, par, order, river)
    low = np.where(river, np.maximum(low, end), low)
    for k in gates:
        p = k["px"][0] * SAMPLES + k["px"][1]
        if river[p]:
            low[p] = k["level"]
    lev[:] = low
    L = lev.reshape(shape)
    d, (ii, jj) = ndimage.distance_transform_edt(~riv, return_indices=True)
    nl = L[ii, jj]
    nq = Q[ii, jj]
    half = np.maximum(_half_px(nq, px), 0.5)
    g = np.minimum(ground, np.where(np.isfinite(V), V, np.inf))
    g = _fill_under(g, riv, L, start)
    reach = half + 1.5
    # the sides of a deep cut keep the ground's own roughness
    cut = ground - g
    rough = ground - ndimage.gaussian_filter(ground, 5.0)
    keep = DETAIL * _smooth(cut / 60.0) * _smooth((d - reach) / 12.0) * _smooth(rim / 24.0)
    g = np.minimum(np.maximum(g + keep * np.clip(rough, -60.0, 60.0), np.minimum(g, nl + BANK)), ground + (g > ground) * 1e4)
    g = np.maximum(g, nl + BANK - _fall(d - reach, px))
    flat = np.ascontiguousarray(river)
    lf = np.ascontiguousarray(lev, dtype=np.float64)
    hf = _half_px(Q, px).ravel()
    df = depth_m(Q).ravel()
    to_line = d.copy()
    at = nl.astype(np.float64)
    _line_dist(flat, par, lf, to_line, at, SAMPLES)
    wide = np.full(shape, np.nan)
    _wide_beds(flat, hf, lf, df, wide, SAMPLES)
    b = _profile(to_line, _half_px(nq, px), depth_m(nq))
    near = np.isfinite(b) & ~np.isfinite(wide)
    g = np.where(near, at + b, g)
    g = np.fmin(g, wide)
    g[riv] = np.minimum(g, L - depth_m(Q))[riv]
    before = g.copy()
    _corners(flat, par, g, lf, df, SAMPLES)
    bed = near | (g < before) | np.isfinite(wide)
    _apply_cuts.step = EASE * px
    return _apply_cuts(ground, ground - g.astype(np.float32), cuts, rim, bed), np.where(near, at, np.nan)


def _fill_under(g, riv, level, start):
    """Fills the hollows a river runs over up to it: the ground that cannot drain (below the river's lowest way out)
    and holds a river above it. Hollows reaching the block's edge are left to the edge's own rule (_edge_cuts)."""
    z = np.where(riv, np.maximum(g, level), g).astype(np.float32)
    out = np.full(g.shape, np.nan, np.float32)
    for side in ("n", "s", "w", "e"):
        _edge(out, side)[:] = _edge(z, side)
    end = np.isfinite(start)
    out[end] = np.minimum(start, z)[end]
    z = np.ascontiguousarray(np.where(riv, level, g).astype(np.float32))
    F = _flood(z, out, np.zeros(g.shape, np.int32))[0].reshape(g.shape)
    deep = F > g + 0.3
    lab, n = ndimage.label(deep, np.ones((3, 3)))
    if n == 0:
        return g
    over = riv & (g < level - 0.3) & deep
    hit = np.zeros(n + 1, dtype=bool)
    hit[np.unique(lab[over])] = True
    hit[0] = False
    fill = hit[lab]
    out = g.copy()
    d = ndimage.distance_transform_edt(~riv)
    out[fill] = np.maximum(g, F + 0.5 + FAN * 30.0 * np.minimum(d, 60.0))[fill]
    return out


def _polylines(src, river, par, q, lev):
    """The rivers as lines, largest source first, each down to its end or to the river it joins (that px included)."""
    done = np.zeros(river.size, dtype=bool)
    size = [float(q[p]) if river[p] else -1.0 for p in src]
    out = []
    for n in np.argsort(-np.array(size), kind="stable"):
        p = int(src[n])
        if not river[p] or done[p]:
            continue
        pts = []
        while p >= 0:
            pts.append((p // SAMPLES, p % SAMPLES, float(lev[p]), float(width_m(q[p]))))
            if done[p]:
                break
            done[p] = True
            p = int(par[p])
        if len(pts) >= 2:
            out.append(np.array(pts, dtype=np.float32))
    return out


# --- the water the game draws ----------------------------------------------------------------------------------------

def level_map(final: np.ndarray, water: np.ndarray, inland: np.ndarray) -> np.ndarray | None:
    """The water level (m, final heights) Crest should use at each sample, or None when that is the plain sea level
    everywhere. water: final levels, NaN where there is none. Dry ground near water keeps the water's level as long as
    that is under the ground: the level falls away beneath the hills, not beside the shore."""
    wet = np.isfinite(water)
    dry_low = inland & (final < 0.0) & ~wet
    if not wet.any() and not dry_low.any():
        return None
    under = final - LAND_MARGIN
    out = np.minimum(under, 0.0)
    if wet.any():
        dist, (ii, jj) = ndimage.distance_transform_edt(~wet, return_indices=True)
        near = (dist <= NEAR_WATER) & ~wet
        # Right at the water only a little under the ground: the water between a narrow river and its bank is drawn
        # between their two levels.
        shore = final - np.clip(SHORE_MARGIN + 0.17 * (dist - 1.0), SHORE_MARGIN, LAND_MARGIN)
        out[near] = np.minimum(shore[near], water[ii[near], jj[near]])
        out[wet] = water[wet]
    sea = (final < 0.0) & ~inland & ~wet
    out[sea] = 0.0
    out[dry_low] = under[dry_low]
    return out.astype(np.float32)


def pack_lines(lines, vertical: float) -> bytes:
    """Rivers for the game: int32 count, then per line int32 n and n x 4 float32 (row px, col px, level m, width m)."""
    parts = [np.array([len(lines)], dtype="<i4").tobytes()]
    for a in lines:
        b = a.astype("<f4", copy=True)
        b[:, 2] *= float(vertical)
        parts.append(np.array([len(b)], dtype="<i4").tobytes())
        parts.append(b.tobytes())
    return b"".join(parts)


def unpack_lines(data: bytes) -> list[np.ndarray]:
    n = int(np.frombuffer(data, "<i4", 1)[0])
    at, out = 4, []
    for _ in range(n):
        m = int(np.frombuffer(data, "<i4", 1, at)[0])
        out.append(np.frombuffer(data, "<f4", 4 * m, at + 4).reshape(m, 4))
        at += 4 + 16 * m
    return out
