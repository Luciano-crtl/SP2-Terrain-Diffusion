"""Rivers and lakes carved into the blocks (P7, fine level), and the water levels the game hands to Crest.

Inputs per block: its heights (m, before the vertical exaggeration, rock relief included) and the coarse hydrology of
the cells around it (hydrology.HydroStore). A block works out exactly what its neighbour works out next to their shared
edge, so carving never opens a seam:

- links: the coarse D8 network turned into steps between edge-adjacent cells (a diagonal step goes through one of the
  two cells beside it, by a rule every block applies the same way);
- gates: where a link crosses a cell edge (the lowest point of the edge, away from block corners) and the water level
  there (that height minus DELTA: the fine ground decides, the coarse levels sit hundreds of metres off it). A gate on
  a block edge is written to the world's gate log by the first block that needs it and read back by the neighbour:
  their edge heights differ by millimetres, which could still move an argmin;
- stubs: at a block edge a river crosses straight for S px on each side, at its gate's level upstream of the edge and
  dropping at the link's coarse slope (G) downstream of it; all else a block carves keeps at least S px from the
  block's edges, and S is more than the carving reaches, so the carving next to an edge only depends on the stubs
  both blocks know;
- inside a cell (cells upstream first): priority-flood from the exit gate over the block's own heights gives every
  pixel its way out (a tree: rivers join, never cross; a river across a depression follows its floor); the coarse
  discharge enters at the entry gates and the cell's own runoff is spread over it; river pixels = discharge >= Q_RIVER.
  Water level: the ground minus DELTA (over a lake or the sea, their level), never rising downstream (a sill on the
  way is cut through, CUT_MAX deep at most: under a higher rise the river sinks before it and the river past it starts
  again as a spring). An internal exit gate above the water coming to it is lowered to it, by CUT_MAX at most. A
  block-edge exit is shared and stays. Water coming to an exit lower than that is held up to it in a pond where the
  ground holds one, else the river sinks at the bottom of its course and the river past the rise starts as a spring
  (water never climbs). Near an exit the level climbs at most RAMP upstream (a cut, not a waterfall);
- carving: every river pixel cuts a parabolic channel (width 7.2 Q^0.5 m, depth 0.27 Q^0.39 m, Leopold & Maddock),
  raises banks where the ground is lower than the water (LEVEE_MAX at most) and cuts valley walls back to TAN_WALL
  (cones that end softly; inside the block they reach as far as a deep cut needs to meet the ground, and where the
  river runs deep under its ground they are gentler, TAN_DEEP: a cut through a rise opens as a valley); river pixels
  on a lake or the sea are not carved;
- lakes: the lake's cells give a membership field (bilinear between cell centres); inside it, ground below the level
  is lake bed (at least LAKE_DEPTH under water) and a rim lifts low ground just outside; a dry lake (salt flat) is
  filled flat at its level. Ground below sea level in an inland basin is marked, so the sea does not flood it.

The water level map (`level_map`) is what Crest should use at each sample: the level of the water where there is
water, 0 at sea, and under the ground elsewhere (close to the water's level near it, so the edges of narrow rivers
are not dragged down by interpolation).
"""
from __future__ import annotations

import math

import numpy as np
from scipy import ndimage

from . import blocks
from . import hydrology as H

try:
    from numba import njit
except Exception:  # pragma: no cover - numba ships with the pipeline's dependencies
    njit = None

CELL = H.CELL_PX
WIN = 8                  # cells of hydrology read around a block (the block is cells 3 and 4 of it)
S_MAX = 40               # px: gates keep this far from block lines; every stub and band fits in it
SPILL = 64               # px: a cell's rivers may wander this far into the neighbouring cells of the same block (a valley
                         # just across the cell's edge is followed instead of the hillside next to it)
GATE_END = 12            # px: gates keep this far from the other ends of their edge
R_WALL = 7               # px: reach of the carving beyond a river's banks at block edges (stubs), and the least elsewhere
R_INNER = 64             # px: the most it reaches inside a block, where a deep cut needs walls that meet the ground
R_LOOK = 10              # px: how far around a river point the ground is looked at to size that reach (the cut
                         # itself, not the mountains beside the valley)
TAN_WALL = 0.55          # slope of the valley walls a river cuts (29 deg: steeper ground near the river is cut back)
TAN_DEEP = 0.35          # the same where the river runs deep under its ground: a cut through a rise opens as a valley
DEEP_M = (10.0, 80.0)    # m: cut depths between which the wall slope goes from TAN_WALL to TAN_DEEP
TAN_LEVEE = 0.25         # slope of the banks it raises (narrow: ~2 px stay above the water, lower ground beyond is left)
LEVEE_MAX = 3.0          # m: most a bank raises the ground (a natural levee, not a dam across a valley or a ridge at sea)
SOFT = 4.0               # m: how fast walls and banks stop at the end of the reach
DELTA = 1.0              # m: a river's water under its ground
RAMP = 0.25              # m/m: steepest a river climbs upstream of an exit gate that sits below its ground (a cut that
                         # tapers off, not a waterfall onto the gate; never deeper than CUT_MAX: past that, a waterfall)
POND_MIN = 0.5           # m: water held this far above where it would run makes a pond (or, if nothing holds it, a sink)
CUT_MAX = 120.0          # m: deepest a river is cut into its ground (a gate lowered to the water coming to it, a sill on
                         # its way); deeper, it sinks before the rise and comes back as a spring past it
CANYON_MIN = 5.0         # m: a river cut deeper than this into its ground is in a canyon (the stretch that sinks)
STUB_SLOPE = 0.03        # m/m: steepest a stub drops downstream of its block edge (the coarse slope of the link)
EPS = 0.001              # m/px: slope the flood gives to flats
ROUTE_NOISE = 3.0        # m: noise on the heights rivers are routed on (flats get winding courses, not straight lines)
ROUTE_SCALE = 24.0       # px: its feature size
LAKE_DEPTH = 0.5         # m: least depth of a lake
RIM = 2.0                # m: rim above a lake's level where the ground just outside it is low
LAND_MARGIN = 2.0        # m: the level map stays this far under dry ground
NEAR_PX = 4              # px: dry ground this close to water gets the water's level (under the ground)
W_MIN, W_MAX = 6.0, 1600.0


def width_m(q):
    return np.clip(7.2 * np.sqrt(np.maximum(q, 0.0)), W_MIN, W_MAX)


def depth_m(q):
    return 0.27 * np.maximum(q, 0.0) ** 0.39


def half_px(q, spacing: float) -> float:
    """Half the channel width in px, capped so the reach fits in S_MAX."""
    return float(min(float(width_m(q)) / 2.0 / spacing, S_MAX - R_WALL - 6))


def stub_px(q, spacing: float) -> int:
    """Length of a river's straight stub on each side of a block edge: more than its carving reaches."""
    return int(math.ceil(half_px(q, spacing) + R_WALL)) + 2


# --- the network around a block --------------------------------------------------------------------------------------

def _d8(code):
    return H.D8[int(code)]


def links(cw: dict, bi: int, bj: int):
    """Edge-adjacent steps of the coarse network that touch the block's cells.

    cw: hydrology cells of the WIN x WIN window starting at cell (2 bi - 4, 2 bj - 4). Returns {(a, b): link} with a, b
    window indices (row, col) of the upstream and downstream cell and link = {"q", "drop", "own", "to"}: discharge, the
    coarse drop between the two cells per native px (G, >= 0), whether it carries the upstream cell's own water (else
    it only passes through the middle of a diagonal), and for a step into the middle cell of a diagonal, the cell the
    water goes on to."""
    q, rcv, G, F, kind = cw["q"], cw["rcv"], cw["G"], cw["F"], cw["kind"]
    n = q.shape[0]
    block = {(3, 3), (3, 4), (4, 3), (4, 4)}
    out = {}

    def add(a, b, qq, own, to=None):
        if a not in block and b not in block:
            return
        drop = max(float(G[a]) - float(G[b]), 0.0) / CELL
        old = out.get((a, b))
        if old is None:
            out[(a, b)] = {"q": float(qq), "drop": drop, "own": own, "to": to}
        else:  # two links on one edge (a cell's own and one passing through): one river
            old["q"] += float(qq)
            old["drop"] = max(old["drop"], drop)
            old["own"] = old["own"] or own
            if to is not None and old["to"] is None:
                old["to"] = to

    def target(i, j):
        if rcv[i, j] < 0:
            return None
        di, dj = _d8(rcv[i, j])
        return i + di, j + dj

    for i in range(1, n - 1):
        for j in range(1, n - 1):
            if q[i, j] < H.Q_RIVER or (kind[i, j] & H.SEA) or rcv[i, j] < 0:
                continue
            t = target(i, j)
            ti, tj = t
            back = target(ti, tj)
            if back == (i, j):  # two tiles disagree across their seam: the lower cell keeps the water
                if (F[i, j], i, j) < (F[ti, tj], ti, tj):
                    continue
            di, dj = ti - i, tj - j
            if di and dj:
                m1, m2 = (ti, j), (i, tj)

                def score(m):
                    own = q[m] >= H.Q_RIVER and rcv[m] >= 0
                    joins = own and target(*m) == (ti, tj)
                    return (0 if joins else 1 if not own else 2, int(bool(kind[m] & H.SEA)), float(G[m]), m)

                m = min((m1, m2), key=score)
                add((i, j), m, q[i, j], True, to=(ti, tj))
                add(m, (ti, tj), q[i, j], False)
            else:
                add((i, j), (ti, tj), q[i, j], True)
    return out


def edge_geometry(a, b, ci0: int, cj0: int, i0: int, j0: int):
    """The cell edge between window cells a and b in block-local samples: (axis, line, start), axis "h" for a row (the
    edge runs along j from column `start`, 0..CELL), "v" for a column, plus its log key."""
    (ai, aj), (bi_, bj_) = a, b
    if ai != bi_:
        top = min(ai, bi_)
        line = CELL * (ci0 + top + 1) - i0
        start = CELL * (cj0 + aj) - j0
        return "h", line, start, f"h,{ci0 + top},{cj0 + aj}"
    left = min(aj, bj_)
    line = CELL * (cj0 + left + 1) - j0
    start = CELL * (ci0 + ai) - i0
    return "v", line, start, f"v,{ci0 + ai},{cj0 + left}"


# --- numba kernels ---------------------------------------------------------------------------------------------------

if njit is not None:
    _DI = np.array([-1, -1, 0, 1, 1, 1, 0, -1], dtype=np.int64)
    _DJ = np.array([0, 1, 1, 1, 0, -1, -1, -1], dtype=np.int64)
    _DL = np.array([1.0, math.sqrt(2.0), 1.0, math.sqrt(2.0), 1.0, math.sqrt(2.0), 1.0, math.sqrt(2.0)])

    @njit(cache=True, nogil=True)
    def _heap_push(keys, seqs, idx, size, k, s, v):
        p = size
        keys[p] = k
        seqs[p] = s
        idx[p] = v
        while p > 0:
            par = (p - 1) >> 1
            if keys[par] < keys[p] or (keys[par] == keys[p] and seqs[par] < seqs[p]):
                break
            keys[par], keys[p] = keys[p], keys[par]
            seqs[par], seqs[p] = seqs[p], seqs[par]
            idx[par], idx[p] = idx[p], idx[par]
            p = par
        return size + 1

    @njit(cache=True, nogil=True)
    def _heap_pop(keys, seqs, idx, size):
        k, v = keys[0], idx[0]
        size -= 1
        keys[0], seqs[0], idx[0] = keys[size], seqs[size], idx[size]
        p = 0
        while True:
            l = 2 * p + 1
            if l >= size:
                break
            c = l
            r = l + 1
            if r < size and (keys[r] < keys[l] or (keys[r] == keys[l] and seqs[r] < seqs[l])):
                c = r
            if keys[p] < keys[c] or (keys[p] == keys[c] and seqs[p] < seqs[c]):
                break
            keys[p], keys[c] = keys[c], keys[p]
            seqs[p], seqs[c] = seqs[c], seqs[p]
            idx[p], idx[c] = idx[c], idx[p]
            p = c
        return k, v, size

    @njit(cache=True, nogil=True)
    def _flood(h, mask, seeds, seed_level, eps):
        """Priority-flood from the seed pixels (flat indices) over mask: F (filled heights), par (flat index of the
        pixel each one drains to, -1 for seeds and pixels outside), order (pixels in the order reached, parents first).
        Pixels leave the queue by their own height, not the filled one: past a sill the flood runs down to the floor of
        the depression and spreads up from there, so a river across a depression follows its floor (taking them by the
        filled height would sweep the depression breadth-first: straight lines from the sill)."""
        H_, W_ = h.shape
        N = H_ * W_
        F = np.full(N, np.inf)
        par = np.full(N, -1, dtype=np.int64)
        seen = np.zeros(N, dtype=np.bool_)
        order = np.empty(N, dtype=np.int64)
        keys = np.empty(N + seeds.size, dtype=np.float64)
        seqs = np.empty(N + seeds.size, dtype=np.int64)
        idx = np.empty(N + seeds.size, dtype=np.int64)
        size = 0
        seq = 0
        hf = h.ravel()
        mf = mask.ravel()
        for s in range(seeds.size):
            p = seeds[s]
            if seen[p]:
                continue
            seen[p] = True
            F[p] = seed_level[s]
            size = _heap_push(keys, seqs, idx, size, F[p], seq, p)
            seq += 1
        n = 0
        while size > 0:
            f, p, size = _heap_pop(keys, seqs, idx, size)
            order[n] = p
            n += 1
            i = p // W_
            j = p - i * W_
            for k in range(8):
                a = i + _DI[k]
                b = j + _DJ[k]
                if a < 0 or b < 0 or a >= H_ or b >= W_:
                    continue
                q = a * W_ + b
                if seen[q] or not mf[q]:
                    continue
                seen[q] = True
                fq = f + eps * _DL[k]
                if hf[q] > fq:
                    fq = hf[q]
                F[q] = fq
                par[q] = p
                size = _heap_push(keys, seqs, idx, size, hf[q], seq, q)
                seq += 1
        return F, par, order[:n]

    @njit(cache=True, nogil=True)
    def _accumulate(order, par, inject):
        """Discharge through every pixel: its own inject plus everything upstream."""
        acc = inject.copy()
        for n in range(order.size - 1, -1, -1):
            p = order[n]
            if par[p] >= 0:
                acc[par[p]] += acc[p]
        return acc

    @njit(cache=True, nogil=True)
    def _breach(order, par, h, floor_, river, entry_level, delta):
        """Leaves first: the level a river would have with every sill on its way cut through (its ground minus delta,
        never rising downstream along the river pixels; over a lake or the sea, their level: floor_, -inf on land). An
        entry's water comes in at its gate's level or lower."""
        N = h.size
        hf = h.ravel()
        ff = floor_.ravel()
        U = np.full(N, np.inf)
        for n in range(order.size - 1, -1, -1):
            p = order[n]
            v = hf[p] - delta
            if ff[p] > v:
                v = ff[p]
            e = entry_level[p]
            if e == e and e < v:
                v = e
            if v < U[p]:
                U[p] = v
            r = par[p]
            if r >= 0 and river[p] and U[p] < U[r]:
                U[r] = U[p]
        return U

    @njit(cache=True, nogil=True)
    def _fill(order, par, U, root_level, cut, ramp, cut_max, W, spacing):
        """Roots first: the water level. The breached level, never lower than downstream (water arriving under a root's
        level is held up to it) and, near a root, no more than `ramp` m/m above it (a cut that tapers off upstream, not
        a waterfall onto the gate). A pixel in `cut` carries no water and holds nothing upstream of it."""
        N = U.size
        L = np.full(N, np.nan)
        top = np.full(N, np.inf)
        for n in range(order.size):
            p = order[n]
            r = par[p]
            if r < 0:
                L[p] = root_level[p]
                top[p] = root_level[p]
                continue
            if cut[p]:
                L[p] = -np.inf
                continue
            if cut[r]:
                L[p] = U[p]
                continue
            di = abs(p // W - r // W)
            dj = abs(p % W - r % W)
            step = spacing * (1.4142135623730951 if di + dj == 2 else 1.0)
            t = top[r] + ramp * step
            top[p] = t
            v = U[p]
            if t < v:
                v = t if t > U[p] - cut_max else U[p] - cut_max
            if L[r] > v:
                v = L[r]
            L[p] = v
        return L

    @njit(cache=True, nogil=True)
    def _canyon_cut(order, par, river, L, h, delta, deep, shallow):
        """River pixels in a canyon (cut more than `shallow` into the ground) that, along the river, is somewhere
        deeper than `deep`: the stretch a river sinks under instead of cutting through."""
        N = L.size
        hf = h.ravel()
        comp = np.full(N, -1, dtype=np.int64)
        worst = np.zeros(N)
        nid = 0
        for n in range(order.size):  # roots first: a canyon pixel joins the canyon downstream of it
            p = order[n]
            if not river[p]:
                continue
            d = hf[p] - delta - L[p]
            if not d > shallow:
                continue
            r = par[p]
            if r >= 0 and comp[r] >= 0:
                comp[p] = comp[r]
            else:
                comp[p] = nid
                nid += 1
            if d > worst[comp[p]]:
                worst[comp[p]] = d
        cut = np.zeros(N, dtype=np.bool_)
        for p in range(N):
            if comp[p] >= 0 and worst[comp[p]] > deep:
                cut[p] = True
        return cut

    @njit(cache=True, nogil=True)
    def _trunk_cut(order, par, river, acc, U, h, delta, root):
        """The river pixels from a root up its main stem to the lowest point the water reaches on its own (the first
        whose breached level is its ground's): what a river that cannot climb to its exit leaves dry before it sinks."""
        N = U.size
        hf = h.ravel()
        best = np.full(N, -1, dtype=np.int64)
        for n in range(order.size):
            p = order[n]
            r = par[p]
            if r >= 0 and river[p] and (best[r] < 0 or acc[p] > acc[best[r]]):
                best[r] = p
        cut = np.zeros(N, dtype=np.bool_)
        p = best[root]
        while p >= 0:
            if U[p] >= hf[p] - delta - 1e-6:
                break
            cut[p] = True
            p = best[p]
        return cut

    @njit(cache=True, nogil=True)
    def _carve(h, pi, pj, pL, pq, pw, pt, spacing, tan_levee, soft, half_cap, levee_max):
        """Applies every river point to the heights (in place); pw: reach of each point's walls beyond its banks (px),
        pt: their slope. Returns the water level per sample (NaN = dry)."""
        H_, W_ = h.shape
        upper = np.full((H_, W_), np.inf)
        lower = np.full((H_, W_), -np.inf)
        chan = np.full((H_, W_), np.inf)
        water = np.full((H_, W_), np.nan)
        wdist = np.full((H_, W_), np.inf)
        for k in range(pi.size):
            q = pq[k]
            w = 7.2 * math.sqrt(q)
            if w < 6.0:
                w = 6.0
            if w > 1600.0:
                w = 1600.0
            half = w / 2.0 / spacing
            if half > half_cap:
                half = half_cap
            d = 0.27 * q ** 0.39
            bank = 0.4 * d
            if bank < 1.0:
                bank = 1.0
            L = pL[k]
            R = half + pw[k]
            wet = half if half > 0.5 else 0.5
            r = int(math.ceil(R))
            ci = pi[k]
            cj = pj[k]
            for a in range(max(0, ci - r), min(H_, ci + r + 1)):
                for b in range(max(0, cj - r), min(W_, cj + r + 1)):
                    D = math.sqrt((a - ci) ** 2 + (b - cj) ** 2)
                    if D >= R:
                        continue
                    if D <= wet:
                        x = D / half if half > 0.5 else 0.0
                        if x > 1.0:
                            x = 1.0
                        c = L - d * (1.0 - x * x)
                        if c > L - 0.3:
                            c = L - 0.3
                        if c < chan[a, b]:
                            chan[a, b] = c
                        if D < wdist[a, b]:
                            wdist[a, b] = D
                            water[a, b] = L
                        continue
                    t = (D - wet) / (R - wet)
                    ex = soft * (t / (1.0 - t)) ** 2
                    dm = (D - wet) * spacing
                    up = L + bank + dm * pt[k] + ex
                    lo = L + bank - dm * tan_levee - ex
                    if up < upper[a, b]:
                        upper[a, b] = up
                    if lo > lower[a, b]:
                        lower[a, b] = lo
        for a in range(H_):
            for b in range(W_):
                v = h[a, b]
                if v < lower[a, b]:
                    v = lower[a, b] if lower[a, b] < v + levee_max else v + levee_max
                if v > upper[a, b]:
                    v = upper[a, b]
                if v > chan[a, b]:
                    v = chan[a, b]
                h[a, b] = v
        return water


# --- lakes and basins --------------------------------------------------------------------------------------------

def cell_field(values: np.ndarray, ci0: int, cj0: int, rows: np.ndarray, cols: np.ndarray) -> np.ndarray:
    """Bilinear interpolation of per-cell values (window starting at cell (ci0, cj0)) between cell centres, at native
    sample rows x cols (1-d arrays; returns len(rows) x len(cols))."""
    fi = rows.astype(np.float64) / CELL - 0.5 - ci0
    fj = cols.astype(np.float64) / CELL - 0.5 - cj0
    ii, jj = np.meshgrid(fi, fj, indexing="ij")
    return ndimage.map_coordinates(values.astype(np.float64), [ii, jj], order=1, mode="nearest")


def half_level(level: float, vertical: float) -> float:
    """The level nearest to `level` (raw m) whose exaggerated height a half float holds exactly. Crest keeps the water
    level in R16 unless its animated waves use full precision, so a lake carved for exactly that level meets its shore
    without a step (0.25 m at 512-1024 m, 1 m at 2-4 km otherwise)."""
    v = float(vertical) if vertical else 1.0
    return float(np.float16(float(level) * v)) / v


def lakes_in(cw: dict, vertical: float | None = None) -> list[dict]:
    """The lakes (and dry lakes) of a window: [{id, level, kind, member}] with member the per-cell indicator. With
    vertical, levels are rounded by half_level."""
    level, lake, lkind = cw["level"], cw["lake"], cw["lkind"]
    have = ~np.isnan(level) & (lkind > 0)
    out = []
    for lid in sorted(set(int(x) for x in lake[have])):
        cells = have & (lake == lid)
        lv = float(np.nanmax(level[cells]))
        if vertical is not None:
            lv = half_level(lv, vertical)
        out.append({"id": lid, "level": lv, "kind": int(np.max(lkind[cells])), "member": cells.astype(np.float64)})
    return out


def shape_lakes(h: np.ndarray, cw: dict, ci0: int, cj0: int, rows: np.ndarray, cols: np.ndarray,
                vertical: float | None = None):
    """Lake beds, rims and salt flats on heights sampled at native rows x cols (in place). Returns (water level per
    sample, NaN = no lake water; lake member mask (any lake, member > 0.5))."""
    water = np.full(h.shape, np.nan)
    member_any = np.zeros(h.shape, dtype=bool)
    for lk in sorted(lakes_in(cw, vertical), key=lambda x: -x["level"]):
        m = cell_field(lk["member"], ci0, cj0, rows, cols)
        if m.max() <= 0.2:
            continue
        L = lk["level"]
        inside = m > 0.5
        below = inside & (h < L)
        member_any |= inside
        if lk["kind"] == H.DRY:
            h[below] = L  # a salt flat: filled flat, dry
            continue
        h[below] = np.minimum(h[below], L - LAKE_DEPTH)
        water[below] = L
        s = smoothstep(0.2, 0.5, m)
        band = (m > 0.2) & ~inside
        rim = L + RIM * s - (1.0 - s) * 300.0
        h[band] = np.maximum(h[band], rim[band])
    return water, member_any


def smoothstep(e0, e1, x):
    t = np.clip((np.asarray(x, dtype=np.float64) - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


# --- one block ---------------------------------------------------------------------------------------------------

class BlockRivers:
    """Carves one block. Use: r = BlockRivers(cells, gates, bi, bj, spacing); h2, water, inland = r.apply(h)."""

    def __init__(self, cw: dict, gates, bi: int, bj: int, spacing: float, seed: int = 0, vertical: float = 1.0):
        self.cw = cw
        self.vertical = float(vertical)
        self.seed = int(seed) & 0x7FFFFFFF
        self.gates = gates
        self.bi, self.bj = bi, bj
        self.s = float(spacing)
        self.i0, self.j0 = blocks.origin(bi, bj)
        self.ci0, self.cj0 = 2 * bi - 4, 2 * bj - 4
        self.info = {"rivers": 0, "riverPx": 0, "lakePx": 0, "gates": 0, "repaired": 0, "repairedM": 0.0, "ponds": 0,
                     "pondPx": 0, "sinks": 0, "sinkM": 0.0, "ridges": 0}

    # gates ------------------------------------------------------------------------------------------------------

    def _gate(self, a, b, link, h):
        axis, line, start, key = edge_geometry(a, b, self.ci0, self.cj0, self.i0, self.j0)
        n = blocks.BLOCK
        on_block_edge = line in (0, n)
        if on_block_edge:
            stored = self.gates.get(key) if self.gates is not None else None
            if stored is not None:
                return axis, line, start, stored[0], stored[1], True
        # ends of the edge: S_MAX from block lines, GATE_END elsewhere
        m0 = S_MAX if start in (0, n) else GATE_END
        m1 = S_MAX if start + CELL in (0, n) else GATE_END
        t = np.arange(m0, CELL - m1 + 1)
        if axis == "h":
            prof = h[line, start + t].astype(np.float64)
            if not on_block_edge:
                prof = np.minimum(prof, np.minimum(h[line - 1, start + t], h[line + 1, start + t]))
        else:
            prof = h[start + t, line].astype(np.float64)
            if not on_block_edge:
                prof = np.minimum(prof, np.minimum(h[start + t, line - 1], h[start + t, line + 1]))
        sm = ndimage.uniform_filter1d(prof, 5, mode="nearest")
        k = int(np.argmin(sm))
        k = max(k - 2, 0) + int(np.argmin(prof[max(k - 2, 0):k + 3]))  # the floor itself, not its 5 px average
        # The level is the fine terrain's: the lowest point of the (smoothed) edge, a little under it. Both blocks along a
        # block edge see the same edge samples, so they find the same gate (and the first one stores it). The coarse
        # levels are not used: their 7.68 km p5 can sit hundreds of metres off the valley floor at the edge (measured with
        # the model: gates moved up to 440 m), which cut canyons and raised dams. Rivers keep flowing down by the repair in
        # apply (cells upstream first). Under the sea level only in basins below it.
        level = float(prof[k]) - DELTA
        low = ((int(self.cw["kind"][a]) | int(self.cw["kind"][b])) & H.LOW) > 0
        if level < 0.0 and not low:
            level = 0.0
        self.info["gates"] += 1
        tt = int(t[k])
        if on_block_edge and self.gates is not None:
            tt, level = self.gates.put(key, tt, level)
        return axis, line, start, tt, float(level), on_block_edge

    # apply ------------------------------------------------------------------------------------------------------

    def apply(self, h: np.ndarray):
        """Carves h (SAMPLES^2, m, before the vertical exaggeration) in place. Returns (h, water level per sample (raw m,
        NaN = dry), inland mask (ground below sea level that is not sea))."""
        n = blocks.BLOCK
        cw = self.cw
        rows = self.i0 + np.arange(blocks.SAMPLES)
        cols = self.j0 + np.arange(blocks.SAMPLES)

        lake_water, lake_member = shape_lakes(h, cw, self.ci0, self.cj0, rows, cols, self.vertical)
        low = ((cw["kind"] & H.LOW) > 0).astype(np.float64)
        inland = (cell_field(low, self.ci0, self.cj0, rows, cols) > 0.5) | lake_member

        if njit is None:
            return h, lake_water, inland
        net = links(cw, self.bi, self.bj)
        if net:
            from . import fastnoise

            route = h.astype(np.float64) + ROUTE_NOISE * fastnoise.fbm(
                cols[None, :] / ROUTE_SCALE, rows[:, None] / ROUTE_SCALE, self.seed, 701, octaves=2)
        if not net:
            self.info["lakePx"] = int((~np.isnan(lake_water)).sum())
            return h, lake_water, inland

        # Gates and stubs
        S2 = blocks.SAMPLES
        N = S2 * S2
        h64 = h.astype(np.float64)
        # the level water keeps over a lake or the sea (a river reaching one ends there instead of being cut to its bed)
        floor_ = np.where(~np.isnan(lake_water), lake_water, np.where((h64 < 0.0) & ~inland, 0.0, -np.inf))
        block_cells = {(3, 3), (3, 4), (4, 3), (4, 4)}
        gate = {}
        pts_i, pts_j, pts_L, pts_q, pts_w = [], [], [], [], []

        def add_point(i, j, level, q, wall):
            pts_i.append(int(i))
            pts_j.append(int(j))
            pts_L.append(float(level))
            pts_q.append(float(q))
            pts_w.append(float(wall))

        for (a, b), link in sorted(net.items()):
            gate[(a, b)] = self._gate(a, b, link, h)

        def band_of(c):
            qs = [lk["q"] for (a, b), lk in net.items() if a == c or b == c]
            return max(stub_px(q, self.s) for q in qs) if qs else 0

        def stub_level(e, d):
            """Level of block-edge gate e's stub d px into this block (negative: into the neighbour): flat upstream of
            the edge, dropping at the link's coarse slope downstream of it. Both blocks work it out the same way."""
            down = -d if e[0] in block_cells else d
            slope = min(net[e]["drop"], STUB_SLOPE * self.s)
            return gate[e][4] - slope * max(down, 0)

        def inward(axis, line, start, t, depth):
            """The stub's pixels from a block-edge gate `depth` px into the block (the last one is the end)."""
            if axis == "h":
                sgn = 1 if line == 0 else -1
                return [(line + sgn * d, start + t) for d in range(depth + 1)]
            sgn = 1 if line == 0 else -1
            return [(start + t, line + sgn * d) for d in range(depth + 1)]

        for e, (axis, line, start, t, level, edge) in sorted(gate.items()):
            if not edge:
                continue
            q = net[e]["q"]
            S = stub_px(q, self.s)
            sgn = 1 if line == 0 else -1
            for d in range(-S, S + 1):  # straight across the edge, both sides
                if axis == "h":
                    add_point(line + sgn * d, start + t, stub_level(e, d), q, R_WALL)
                else:
                    add_point(start + t, line + sgn * d, stub_level(e, d), q, R_WALL)

        def point_of(e, depth):
            """(the gate's pixel inside the block, its level, the stub before it as (i, j, level))."""
            axis, line, start, t, level, edge = gate[e]
            if not edge:
                p = (line, start + t) if axis == "h" else (start + t, line)
                return p, level, []
            path = inward(axis, line, start, t, depth)
            lv = [stub_level(e, d) for d in range(depth + 1)]
            return path[-1], lv[-1], [(pi, pj, l) for (pi, pj), l in zip(path[:-1], lv[:-1])]

        # Per cell, upstream cells first. Inside a cell the water takes the breached level (sills on its way cut
        # through). An internal exit gate above the water coming to it is lowered to it before the cell downstream uses
        # it as its entry (a canyon through the rise). A block-edge exit gate is shared and stays: water coming to it
        # lower makes a pond up to it where the ground holds one, else the river sinks at the bottom of its course and
        # the stub past the rise starts as a spring (water never climbs).
        cells = self._upstream_first([(3, 3), (3, 4), (4, 3), (4, 4)], net)
        for c in cells:
            exits = [(e, net[e]) for e in sorted(net) if e[0] == c]
            entries = [(e, net[e]) for e in sorted(net) if e[1] == c]
            if not exits and not entries:
                continue
            Sb = band_of(c)
            r0 = CELL * (self.ci0 + c[0]) - self.i0
            c0 = CELL * (self.cj0 + c[1]) - self.j0
            dom = np.zeros((S2, S2), dtype=bool)
            lo_r = r0 - SPILL if r0 > 0 else r0
            hi_r = r0 + CELL + SPILL if r0 + CELL < n else r0 + CELL
            lo_c = c0 - SPILL if c0 > 0 else c0
            hi_c = c0 + CELL + SPILL if c0 + CELL < n else c0 + CELL
            dom[max(lo_r, Sb):min(hi_r, n - Sb) + 1, max(lo_c, Sb):min(hi_c, n - Sb) + 1] = True
            own = np.zeros_like(dom)  # the cell itself: its own runoff falls here, not on the neighbours' margins
            own[max(r0, Sb):min(r0 + CELL, n - Sb) + 1, max(c0, Sb):min(c0 + CELL, n - Sb) + 1] = True
            own_flat = own.ravel()
            if not dom.any():
                continue

            # exits group the entries: a step into the middle of a diagonal goes on where the diagonal goes
            groups = []
            own_exit = None
            if exits:
                own_exit = next((x for x in exits if x[1]["own"]), exits[0])
                for ex in exits:
                    groups.append((ex, []))
                for en in entries:
                    to = en[1]["to"]
                    gi = next((k for k, (ex, _) in enumerate(groups) if to is not None and ex[0][1] == to), None)
                    if gi is None:
                        gi = next(k for k, (ex, _) in enumerate(groups) if ex is own_exit)
                    groups[gi][1].append(en)
            else:
                groups.append((None, entries))

            for ex, ens in groups:
                stub, edge_exit, lv = [], False, None
                if ex is None:
                    roots, root_levels = self._sinks(h, dom, c, lake_water)
                    if not roots:
                        continue
                    qout = sum(lk["q"] for _, lk in ens)
                else:
                    p, lv, stub = point_of(ex[0], Sb)
                    roots, root_levels = [p], [lv]
                    qout = ex[1]["q"]
                    edge_exit = gate[ex[0]][5]
                seeds = np.array([r[0] * S2 + r[1] for r in roots], dtype=np.int64)
                _, par, order = _flood(route, dom, seeds, np.array([v + DELTA for v in root_levels]), EPS)
                inject = np.zeros(N)
                entry_level = np.full(N, np.nan)
                qin, cap_in = 0.0, np.inf
                for e, lk in ens:
                    pe, lve, stub_e = point_of(e, Sb)
                    k = pe[0] * S2 + pe[1]
                    inject[k] += lk["q"]
                    entry_level[k] = lve if np.isnan(entry_level[k]) else min(entry_level[k], lve)
                    cap_in = min(cap_in, lve)
                    qin += lk["q"]
                    for (si, sj, sl) in stub_e:
                        add_point(si, sj, sl, lk["q"], R_WALL)
                local = max(qout - qin, 0.0) if ex is not None and ex is own_exit and ex[1]["own"] else 0.0
                reached = order[own_flat[order]]
                if local > 0 and reached.size:
                    inject[reached] += local / reached.size
                acc = _accumulate(order, par, inject)
                river = acc >= H.Q_RIVER
                river[seeds] = False
                ramp = RAMP if ex is not None else np.inf
                root_level = np.full(N, np.nan)
                for r, v in zip(seeds, root_levels):
                    root_level[r] = v
                # Levels, the exit's case and the rivers that sink, until no river runs in a cut deeper than CUT_MAX:
                # a river sinks before such a rise and the river past it starts again as a spring.
                cut = np.zeros(N, dtype=np.bool_)
                mode, u_in, low, pond = "river", np.inf, lv, None
                for _ in range(6):
                    riv = river & ~cut
                    U = _breach(order, par, h64, floor_, riv, entry_level, DELTA)
                    mode, u_in, low, pond = "river", np.inf, lv, None
                    if ex is not None:
                        kids = np.nonzero((par == seeds[0]) & riv)[0]
                        u_in = float(U[kids].min()) if kids.size else np.inf
                        if not edge_exit:
                            if u_in < lv - CUT_MAX:
                                mode = "sink"
                            elif u_in < lv - 1e-6:
                                mode, low = "lower", u_in
                        elif u_in < lv - POND_MIN:
                            mode = "pond" if cap_in >= lv - POND_MIN else "sink"
                        root_level[seeds[0]] = low
                    L = _fill(order, par, U, root_level, cut, ramp, CUT_MAX, S2, self.s)
                    if mode == "pond":
                        pond = self._pond(h, dom, riv & (L > U + POND_MIN), lv, lake_water)
                        if pond is False:
                            mode, pond = "sink", None
                    sunk = np.zeros(N, dtype=np.bool_)
                    if mode == "sink":
                        sunk = _trunk_cut(order, par, riv, acc, U, h64, DELTA, seeds[0])
                        L = _fill(order, par, U, root_level, cut | sunk, ramp, CUT_MAX, S2, self.s)
                    more = _canyon_cut(order, par, riv & ~sunk, L, h64, DELTA, CUT_MAX, CANYON_MIN)
                    if not more.any():
                        cut |= sunk
                        break
                    cut |= more
                    self.info["ridges"] += 1
                river &= ~cut
                if mode == "lower":
                    g = gate[ex[0]]
                    gate[ex[0]] = (g[0], g[1], g[2], g[3], low, g[5])
                    self.info["repaired"] += 1
                    self.info["repairedM"] = round(max(self.info["repairedM"], lv - low), 1)
                    lv = low
                elif mode == "pond" and pond is not None:
                    lake_water[pond] = lv
                    floor_[pond] = lv
                    self.info["ponds"] += 1
                    self.info["pondPx"] += int(pond.sum())
                elif mode == "sink":
                    self.info["sinks"] += 1
                    self.info["sinkM"] = round(max(self.info["sinkM"], lv - u_in), 1)

                for (si, sj, sl) in stub:
                    add_point(si, sj, sl, qout, R_WALL)
                if getattr(self, "debug", None) is not None:
                    self.debug.append((order, par, L, river))
                idx = np.nonzero(river)[0]
                if idx.size:
                    ri, rj = idx // S2, idx % S2
                    keep = ~np.isfinite(floor_[ri, rj])  # on a lake or the sea that water is the river's (no carving)
                    for i_, j_, l_, q_ in zip(ri[keep].tolist(), rj[keep].tolist(), L[idx][keep].tolist(),
                                              acc[idx][keep].tolist()):
                        add_point(i_, j_, l_, q_, -1.0)
                    self.info["rivers"] += 1
                if ex is not None:
                    add_point(roots[0][0], roots[0][1], lv, qout, -1.0 if not edge_exit else R_WALL)

        if not pts_i:
            self.info["lakePx"] = int((~np.isnan(lake_water)).sum())
            return h, lake_water, inland
        pi = np.array(pts_i, dtype=np.int64)
        pj = np.array(pts_j, dtype=np.int64)
        pL = np.array(pts_L, dtype=np.float64)
        pq = np.array(pts_q, dtype=np.float64)
        pw = np.array(pts_w, dtype=np.float64)
        pt = np.full(pw.shape, TAN_WALL)
        auto = pw < 0
        if auto.any():
            # inside the block a river deep under its ground opens a valley (gentler walls), and the walls reach as far
            # as they need to meet the ground, never the block edge
            ai, aj = pi[auto], pj[auto]
            depth = h64[ai, aj] - DELTA - pL[auto]
            f = np.clip((depth - DEEP_M[0]) / (DEEP_M[1] - DEEP_M[0]), 0.0, 1.0)
            pt[auto] = TAN_WALL + (TAN_DEEP - TAN_WALL) * f
            hmax = ndimage.maximum_filter(h64, size=2 * R_LOOK + 1, mode="nearest")
            half = np.minimum(width_m(pq[auto]) / 2.0 / self.s, S_MAX - R_WALL - 6)
            bank = np.maximum(0.4 * depth_m(pq[auto]), 1.0)
            need = (np.maximum(hmax[ai, aj], h64[ai, aj]) - pL[auto] - bank) / (pt[auto] * self.s) + 3.0
            room = np.minimum(np.minimum(ai, aj), np.minimum(n - ai, n - aj)) - half - 2.0
            pw[auto] = np.minimum(np.clip(need, R_WALL, R_INNER), np.maximum(room, R_WALL))
        work = h64.copy()
        rwater = _carve(work, pi, pj, pL, pq, pw, pt, self.s, TAN_LEVEE, SOFT, float(S_MAX - R_WALL - 6), LEVEE_MAX)
        h[...] = work
        water = np.where(np.isnan(lake_water), rwater, lake_water)
        self.info["riverPx"] = int(np.isfinite(rwater).sum())
        self.info["lakePx"] = int((~np.isnan(lake_water)).sum())
        return h, water, inland

    @staticmethod
    def _upstream_first(cells, net):
        """The block's cells ordered so that a cell comes after every cell of the block that flows into it (the order
        given where a loop would leave no choice)."""
        inside = set(cells)
        ups = {c: {a for (a, b) in net if b == c and a in inside and a != c} for c in cells}
        done, out = set(), []
        while len(out) < len(cells):
            ready = [c for c in cells if c not in done and ups[c] <= done]
            if not ready:
                ready = [next(c for c in cells if c not in done)]
            out.append(ready[0])
            done.add(ready[0])
        return out

    @staticmethod
    def _pond(h, dom, held, level, lake_water):
        """The pond a river held at `level` near a block-edge exit makes: the ground under the level around the held
        river pixels (flat mask `held`). None when no ground is under it (the held water runs in a cut); False when the
        water would run out of the cell's domain, where nothing holds it."""
        wet = dom & (h < level) & np.isnan(lake_water)
        hit = held.reshape(h.shape) & wet
        if not hit.any():
            return None
        eight = np.ones((3, 3), dtype=bool)
        lab, _ = ndimage.label(wet, structure=eight)
        ids = np.unique(lab[hit])
        pond = np.isin(lab, ids[ids > 0])
        ring = ndimage.binary_dilation(pond, structure=eight) & ~dom
        if (h[ring] < level).any():
            return False
        return pond

    def _sinks(self, h, dom, c, lake_water):
        """Roots for a cell with rivers in and no way out: its sea, its lake, else its lowest pixel."""
        kind = int(self.cw["kind"][c])
        if kind & H.SEA:
            sel = dom & (h < 0.0)
            if sel.any():
                ii, jj = np.nonzero(sel)
                return list(zip(ii.tolist(), jj.tolist())), [0.0] * ii.size
        sel = dom & ~np.isnan(lake_water)
        if sel.any():
            ii, jj = np.nonzero(sel)
            return list(zip(ii.tolist(), jj.tolist())), lake_water[ii, jj].tolist()
        if not dom.any():
            return [], []
        k = int(np.argmin(np.where(dom, h, np.inf)))
        i, j = divmod(k, h.shape[1])
        return [(i, j)], [float(h[i, j]) - DELTA]


def level_map(final: np.ndarray, water: np.ndarray, inland: np.ndarray, vertical: float) -> np.ndarray | None:
    """The water level (m, final heights) Crest should use at each sample, or None when that is the plain sea level
    everywhere (no river, lake or dry inland ground below sea level)."""
    wet = np.isfinite(water)
    dry_low = inland & (final < 0.0) & ~wet
    if not wet.any() and not dry_low.any():
        return None
    W = np.where(wet, water * float(vertical), np.nan)
    out = np.minimum(final - LAND_MARGIN, 0.0)
    if wet.any():
        dist, (ii, jj) = ndimage.distance_transform_edt(~wet, return_indices=True)
        near = (dist <= NEAR_PX) & ~wet
        out[near] = np.minimum(final[near] - LAND_MARGIN, W[ii[near], jj[near]])
        out[wet] = W[wet]
    sea = (final < 0.0) & ~inland & ~wet
    out[sea] = 0.0
    out[dry_low] = final[dry_low] - LAND_MARGIN
    return out.astype(np.float32)
