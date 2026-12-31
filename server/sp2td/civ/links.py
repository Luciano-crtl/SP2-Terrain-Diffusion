"""Roads. Between cities: who is linked to whom and through which squares comes from the coarse map; where such a road crosses a
region's border is decided on the ground and the rivers of the border alone (what drainage.solve_edge used), so both regions meet
at the same cell. Inside a region the roads run on the 240 m ground."""
from __future__ import annotations

import heapq

import numpy as np
from numba import njit

from .. import drainage as D, hydrology as H, valleys as V

LONGEST = 15  # squares (115 km) between two linked cities
DETOUR = 5  # squares a road may leave the box around its two cities
SQUARE = H.CELL_PX // D.CELL  # cells
PER_REGION = D.N // SQUARE
BAND = 40  # cells the crossing of a border looks at on each side of it
ALONG = 24  # cells it may move along the border
APART = 5  # cells between a railway and a road where they cross a border
STIFF = 3.0  # what a slope is to a railway against a road
COUNTRY_MOST = 2.5  # times the cost of level ground: a border harder to pass has no country road
D8I = np.array([d[0] for d in H.D8], dtype=np.int64)
D8J = np.array([d[1] for d in H.D8], dtype=np.int64)
SWAPPED = np.array([[k for k, d in enumerate(H.D8) if d == (b, a)][0] for a, b in H.D8], dtype=np.int64)


# --- between cities ----------------------------------------------------------------------------------------------------

def pairs(cities: list) -> list:
    """Linked cities: no third one is closer to both than they are to each other (relative neighbourhood graph)."""
    p = np.array([c[:2] for c in cities], dtype=np.int64).reshape(-1, 2)
    if len(p) < 2:
        return []
    d = ((p[:, None] - p[None]) ** 2).sum(-1)
    out = []
    for a in range(len(p)):
        for b in range(a + 1, len(p)):
            if d[a, b] <= LONGEST ** 2 and not (np.maximum(d[a], d[b]) < d[a, b]).any():
                out.append(tuple(sorted((tuple(p[a].tolist()), tuple(p[b].tolist())))))
    return sorted(out)


def route(mean: np.ndarray, si0: int, sj0: int, a: tuple, b: tuple, vertical: float) -> list | None:
    """The squares of the road from city a to city b (side by side, never corner to corner), or None: the sea is between them.
    mean: the coarse elevation from square (si0, sj0) on; only the box around the two, DETOUR wider, counts."""
    i0, i1 = min(a[0], b[0]) - DETOUR, max(a[0], b[0]) + DETOUR
    j0, j1 = min(a[1], b[1]) - DETOUR, max(a[1], b[1]) + DETOUR
    best, back, heap = {a: 0.0}, {}, [(0.0, a)]
    while heap:
        c, at = heapq.heappop(heap)
        if at == b:
            break
        if c > best[at]:
            continue
        for di, dj in ((-1, 0), (0, -1), (0, 1), (1, 0)):
            n = (at[0] + di, at[1] + dj)
            if not (i0 <= n[0] <= i1 and j0 <= n[1] <= j1):
                continue
            z, y = float(mean[n[0] - si0, n[1] - sj0]), float(mean[at[0] - si0, at[1] - sj0])
            if z <= 0.0:
                continue
            climb = (z - max(y, 0.0)) * vertical / 200.0
            cost = c + 1.0 + climb * climb + (2.0 if z < 12.0 else 0.0) + (z * vertical / 2000.0) ** 2 * 0.5
            if cost < best.get(n, np.inf):
                best[n] = cost
                back[n] = at
                heapq.heappush(heap, (cost, n))
    if b not in back:
        return None
    way = [b]
    while way[-1] != a:
        way.append(back[way[-1]])
    return way[::-1] if len(way) - 1 <= 2.2 * (abs(a[0] - b[0]) + abs(a[1] - b[1])) else None


def crossing(p: tuple, q: tuple, first: int) -> tuple | None:
    """The border between two neighbouring squares: (axis, u, v, square along it) as drainage names borders, or None inside one
    region. first: the first square of region 0."""
    pu, pv, qu, qv = ((k - first) // PER_REGION for k in (*p, *q))
    if pu != qu:
        return "h", max(pu, qu), pv, (p[1] - first) % PER_REGION
    if pv != qv:
        return "v", pu, max(pv, qv), (p[0] - first) % PER_REGION
    return None


# --- on the ground -----------------------------------------------------------------------------------------------------

@njit(cache=True, nogil=True)
def _step(g, price, flow, road, i, j, a, b, cell):
    """Cost (m of level road) from a cell to a neighbour; the same both ways."""
    diag = i != a and j != b
    L = cell * (1.41421356 if diag else 1.0)
    s = abs(g[a, b] - g[i, j]) / L
    c = 1.0 + 60.0 * s * s
    if s > 0.07:
        c += 45.0 * (s - 0.07)  # hairpins: longer the more there is to climb
    wet, wet2 = price[i, j] > 0.0, price[a, b] > 0.0
    if wet and wet2:
        c *= 3.0
    c *= L
    if wet != wet2:
        c += 0.5 * max(price[i, j], price[a, b])
    elif diag and not wet and price[i, b] > 0.0 and price[a, j] > 0.0:  # a river through the gap between two corners
        for x, y, x2, y2 in ((i, b, a, j), (a, j, i, b)):
            k = flow[x, y]
            if k >= 0 and x + D8I[k] == x2 and y + D8J[k] == y2:
                c += max(price[i, b], price[a, j])
                break
    if road[i, j] and road[a, b]:
        c *= 0.3
    return c


@njit(cache=True, nogil=True)
def cheapest(g, block, price, flow, road, sources, goal, most, cell):
    """Least costs from the sources (flat indices), over cells not blocked. Stops at the first cell of `goal` reached (its index
    comes back, else -1) and at cost `most`."""
    h, w = g.shape
    dist = np.full(h * w, np.inf)
    par = np.full(h * w, -1, np.int64)
    cap = 8 * h * w + sources.size + 8
    K = np.empty(cap)
    I = np.empty(cap, np.int64)
    n = 0
    for s in sources:
        if not block[s // w, s % w]:
            dist[s] = 0.0
            K[n] = 0.0
            I[n] = s
            n += 1
    while n > 0:
        key, u = K[0], I[0]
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
                K[p] = K[c]
                I[p] = I[c]
                p = c
            K[p] = k
            I[p] = idx
        if key > dist[u]:
            continue
        i, j = u // w, u % w
        if goal[i, j]:
            return dist, par, u
        for d in range(8):
            a, b = i + D8I[d], j + D8J[d]
            if a < 0 or a >= h or b < 0 or b >= w or block[a, b]:
                continue
            nd = key + _step(g, price, flow, road, i, j, a, b, cell)
            v = a * w + b
            if nd < dist[v] and nd <= most:
                dist[v] = nd
                par[v] = u
                c = n
                while c > 0:
                    p = (c - 1) >> 1
                    if K[p] <= nd:
                        break
                    K[c] = K[p]
                    I[c] = I[p]
                    c = p
                K[c] = nd
                I[c] = v
                n += 1
    return dist, par, -1


def path_to(par: np.ndarray, t: int) -> np.ndarray:
    p = [int(t)]
    while par[p[-1]] >= 0:
        p.append(int(par[p[-1]]))
    return np.array(p[::-1], dtype=np.int64)


def bridge_price(q, size: float) -> np.ndarray:
    """What crossing a river costs, in m of level road (0: no river)."""
    q = np.asarray(q, dtype=np.float64)
    return np.where(q >= D.Q_MIN, 900.0 + 40.0 * V.width_m(np.maximum(q, D.Q_MIN)) * size, 0.0)


def border(plans, hydro, layout, axis: str, u: int, v: int):
    """The ground around a border as gate() wants it: heights, sea, river discharge and flow, the border running along rows."""
    win = D.edge_window(axis, u, v)
    ground, edge = plans.ground_window(*win), plans.edge(axis, u, v)
    fields = D.climate_fields(hydro, layout, *win)
    if ground is None or edge is None or fields is None:
        raise RuntimeError(f"border {axis} ({u},{v}): its files are missing")
    sea = D.sea_mask(ground, fields[3])
    q = np.zeros(ground.shape)
    flow = np.full(ground.shape, -1, dtype=np.int64)
    turn = {d: k for k, d in enumerate(H.D8)}
    for river, path in zip(edge["gates"], edge["paths"]):
        r, c = path[:, 0].astype(np.int64), path[:, 1].astype(np.int64)
        q[r, c] = np.maximum(q[r, c], river[3])
        for a, b, x, y in zip(r[:-1].tolist(), c[:-1].tolist(), r[1:].tolist(), c[1:].tolist()):
            flow[a, b] = turn.get((x - a, y - b), -1)
    if axis == "v":
        ground, sea, q = ground.T, sea.T, q.T
        flow = np.where(flow >= 0, SWAPPED[flow], -1).T
    return ground, sea, q, flow


def gate(around: tuple, layout, k: int, stiff: float = 1.0, others=()) -> tuple:
    """Where the roads through square k of a border pass: (the cell along the border from its start, the same on both sides, or
    None where nothing passes (the sea); what passing costs). around: border(). stiff: times as steep as the ground is to them (railways);
    others: cells where something passes already."""
    ground, sea, q, flow = around
    E = D.EDGE
    mid = E + k * SQUARE + SQUARE // 2
    lo, hi = max(mid - ALONG, E + 4), min(mid + ALONG, E + D.N - 4)
    part = np.s_[E - BAND:E + BAND, mid - 2 * ALONG:mid + 2 * ALONG]
    left = part[1].start
    g = np.ascontiguousarray(ground[part].astype(np.float64)) * layout.s.vertical_exaggeration * stiff
    block = np.ascontiguousarray(sea[part])
    price = np.ascontiguousarray(bridge_price(q[part], layout.s.river_size))
    fl = np.ascontiguousarray(flow[part])
    none = np.zeros(g.shape, dtype=np.bool_)
    cell = D.CELL * layout.spacing
    w = g.shape[1]
    ends = [cheapest(g, block, price, fl, none, np.arange(w, dtype=np.int64) + row * w, none, 1e12, cell)[0].reshape(g.shape)
            for row in (0, g.shape[0] - 1)]
    c = np.arange(lo, hi) - left
    total = ends[0][BAND - 1, c] + ends[1][BAND, c] + np.array([_step(g, price, fl, none, BAND - 1, int(x), BAND, int(x), cell) for x in c])
    total = total + np.abs(c + left - mid) * 0.05 * cell + 5000.0 * (price[BAND - 1, c] + price[BAND, c] > 0.0)
    for o in others:
        total = np.where(np.abs(c + left - E - o) < APART, np.inf, total)
    best = int(np.argmin(total))
    return (int(c[best] + left - E), float(total[best])) if np.isfinite(total[best]) else (None, np.inf)


def gates_of(plans, hydro, layout, u: int, v: int, keys: set, rails: set = frozenset()) -> tuple[dict, list, dict]:
    """The crossings of region (u, v)'s borders: those of the city roads (keys: crossing()), and one for the country roads, where
    passing is easiest, on every border without a city road; and those of the railways, on the borders `rails` ((axis, u, v)). Returns ({key: cell or
    None}, the keys of the country roads, {key: cell} of the railways)."""
    out, country, tracks = {}, [], {}
    for axis, a, b in D.region_edges(u, v).values():
        mine = sorted(k for k in keys if k[:3] == (axis, a, b))
        around = border(plans, hydro, layout, axis, a, b)
        for key in mine:
            out[key] = gate(around, layout, key[3])[0]
        if not mine:
            every = [(cost, k, c) for k in range(PER_REGION) for c, cost in [gate(around, layout, k)] if c is not None]
            cost, k, c = min(every, default=(np.inf, 0, None))
            if cost <= COUNTRY_MOST * 2 * BAND * D.CELL * layout.spacing:
                out[axis, a, b, k] = c
                country.append((axis, a, b, k))
        taken = [c for key, c in out.items() if key[:3] == (axis, a, b) and c is not None]
        if (axis, a, b) in rails:
            cost, k, c = min(((cost, k, c) for k in range(PER_REGION) for c, cost in [gate(around, layout, k, STIFF, taken)] if c is not None), default=(np.inf, 0, None))
            if c is not None:
                tracks[axis, a, b, k] = c
    return out, country, tracks
