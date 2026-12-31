"""Hydroelectric dams and the lakes behind them (stage C6e).

choose() finds steep, narrow valleys with enough water on the plan's 240 m cells, before any road or village: their valley is closed to both. refine() fits the
dam and the water's edge to the survey when the roads are laid. The rest works on the samples of a block or a fine unit and depends on the place alone:
ground() raises the core of the dam (the plugin's masonry stands around it), flood() the water, lines() ends the rivers at the lake.

In the villages' files a dam is a place with the function "hydro": "level" is the height of the lake everywhere, "far" the metres from its water as the survey has it;
its first row is the dam. s: m downstream from its upstream face, t: m along it.
"""
from __future__ import annotations

import numpy as np
from scipy import ndimage

from .. import drainage as D, hydrology as H, valleys
from ..fastnoise import njit

FUNCTION = "hydro"
HEIGHTS = (70.0, 58.0, 47.0, 38.0)  # m of water over the river at the dam
FLOW = 5.0  # m3/s at least
CREST = 540.0  # m of dam at most
OVER = 3.0  # m the crest is over the water
AREA = 0.45, 26.0  # km2 of water
EDGE = 14  # cells between it and the region's border
SPILL = 2.0  # m the land around stands over the water at least
CORE = 12.0, 1.15, 0.5  # m the core goes on level behind the face; its slope under the high middle, and on the banks, where it is a bank of earth
BANKS = 15.0, 35.0  # m of dam: the slope changes between these
REACH = 75.0  # m from the survey's water in which the blocks' ground may be under it
RING = 150.0  # m: there lower ground is closed
THICK = 14.0, 1.0  # m of the crest, and what each metre under it adds: the plugin's masonry


@njit(cache=True, nogil=True)
def _upstream(g, rcv, di, dj, start, level, most):
    """The cells under `level` whose water comes to the start cell through cells like them; how many (0: more than `most`)."""
    n, w = g.shape
    seen = np.zeros(n * w, np.bool_)
    stack = np.empty(most + 8, np.int64)
    out = np.empty(most + 8, np.int64)
    stack[0], k, m = start, 1, 0
    seen[start] = True
    while k > 0:
        k -= 1
        u = stack[k]
        if m >= most:
            return out[:0]
        out[m] = u
        m += 1
        i, j = u // w, u % w
        for d in range(8):
            a, b = i + di[d], j + dj[d]
            if a < 0 or b < 0 or a >= n or b >= w or seen[a * w + b] or g[a, b] >= level:
                continue
            r = rcv[a, b]
            if r >= 0 and a + di[r] == i and b + dj[r] == j and k < most:
                seen[a * w + b] = True
                stack[k] = a * w + b
                k += 1
    return out[:m]


def choose(R, most: int) -> list:
    """The best places for dams in a region (settle.Region): [{"cell", "level" (m), "cells" (of the lake, n x 2)}], none near a city or a border."""
    f, plan = R.f, R.plan
    if most <= 0:
        return []
    N, m = D.N, R.cell
    vert = R.layout.s.vertical_exaggeration
    di, dj = np.array([d[0] for d in H.D8]), np.array([d[1] for d in H.D8])
    g, q = f["g"], f["q"]
    river = f["river"] & (q >= FLOW)
    floor = np.where(f["river"], np.minimum(plan["level"].astype(np.float64) * vert, g + 5.0 * vert), g)
    i, j = np.nonzero(river)
    ok = np.minimum(np.minimum(i, j), N - 1 - np.maximum(i, j)) >= EDGE
    i, j = i[ok], j[ok]
    if not len(i):
        return []
    # Is there a valley: how high the ground gets close by on both sides.
    high = ndimage.maximum_filter(np.where(f["sea"], 0.0, g), 5)
    ok = high[i, j] > floor[i, j] + 45.0
    i, j = i[ok], j[ok]
    rcv = plan["rcv"].astype(np.int64)
    cities = np.array([p["cell"] for p in R.places], dtype=np.float64).reshape(-1, 2)
    found = []
    closed = f["lake"] | f["sea"]
    reach = np.arange(0.5, 3.01, 0.25)
    for a, b in zip(i.tolist(), j.tolist()):
        # which way it flows
        x, y = a, b
        for _ in range(3):
            r = rcv[x, y]
            if r < 0:
                break
            x, y = x + di[r], y + dj[r]
        if (x, y) == (a, b) or not river[x, y]:
            continue
        down = np.array([x - a, y - b], dtype=np.float64)
        down /= np.hypot(*down)
        side = np.array([-down[1], down[0]])
        walls = []
        for s in (1.0, -1.0):
            p = np.array([a, b]) + s * reach[:, None] * side
            walls.append(ndimage.map_coordinates(g, p.T, order=1))
        for height in HEIGHTS:
            level = floor[a, b] + height
            crest = 0.0
            for w in walls:
                k = np.nonzero(w >= level + OVER)[0]
                if not len(k):
                    crest = np.inf
                    break
                crest += reach[k[0]] * m
            if crest > 1.5 * CREST:
                continue
            cells = _upstream(np.ascontiguousarray(g), np.ascontiguousarray(rcv), di, dj, a * N + b, level, int(AREA[1] * 1e6 / (m * m)))
            area = len(cells) * m * m / 1e6
            if area < AREA[0]:
                continue
            ci, cj = cells // N, cells % N
            if min(ci.min(), cj.min()) < EDGE or max(ci.max(), cj.max()) > N - 1 - EDGE or closed[ci, cj].any():
                continue
            lake = np.zeros((N, N), dtype=bool)
            lake[ci, cj] = True
            around = ndimage.binary_dilation(lake, np.ones((3, 3))) & ~lake
            oi, oj = np.nonzero(around & (g < level + SPILL))
            if len(oi) and ((oi - a) ** 2 + (oj - b) ** 2 > 2.9 ** 2).any():  # it would run over elsewhere
                continue
            far = 1e9
            if len(cities):
                far = float(np.sqrt(((cities[:, None] - np.column_stack([ci, cj])[None, ::3]) ** 2).sum(-1).min())) * m / 1000.0
                if far < 4.0:
                    continue
            worth = min(q[a, b], 80.0) ** 0.6 * height / (crest + 120.0) * min(area / 2.0, 1.0) ** 0.5 / (1.0 + max(area - 14.0, 0.0) / 6.0) / (1.0 + min(far, 200.0) / 60.0)
            found.append((worth, a, b, float(level), np.column_stack([ci, cj]), round(crest)))
            break
    out, taken = [], np.zeros((N, N), dtype=bool)
    for worth, a, b, level, cells, crest in sorted(found, key=lambda t: (-t[0], t[1], t[2])):
        if len(out) >= most:
            break
        if taken[cells[:, 0], cells[:, 1]].any() or any((a - o["cell"][0]) ** 2 + (b - o["cell"][1]) ** 2 < (20.0 * R.km) ** 2 for o in out):
            continue
        out.append({"cell": [a, b], "level": round(level, 1), "cells": cells.tolist(), "flow": round(float(q[a, b]), 1), "crest": crest})
        taken[cells[:, 0], cells[:, 1]] = True
    return out


def closed(cells, cell) -> np.ndarray:
    """The 240 m cells of a region that a chosen dam and its lake take."""
    out = np.zeros((D.N, D.N), dtype=bool)
    c = np.asarray(cells)
    out[c[:, 0], c[:, 1]] = True
    out[cell[0], cell[1]] = True
    out = ndimage.binary_dilation(out, np.ones((3, 3)))
    a, b = cell
    out[max(a - 2, 0):a + 3, max(b - 2, 0):b + 3] = True
    return out


def refine(L, site: dict) -> dict | None:
    """The dam and its lake on the survey (L: roads.Laying, before any road): a place for the villages' file, or None where the finer ground has no room for
    it. Closes the ground to what comes later: L.mult, L.flooded."""
    r0, c0 = D.region_start(L.u), D.region_start(L.v)
    k = L.n // D.N
    cells = np.asarray(site["cells"]) - (r0, c0)
    a, b = site["cell"][0] - r0, site["cell"][1] - c0
    plan = closed(cells, (a, b))
    here = L.middle(site["cell"])
    cell = D.CELL * L.spacing
    # The river near the planned place, as it will run.
    t = np.arange(-1.7 * cell, 1.7 * cell + 1.0, 15.0)
    x, z = np.meshgrid(here[0] + t, here[1] - t)
    water, change, known = L.waters.around(x, z) if L.waters is not None else (np.full(x.shape, np.nan), np.zeros(x.shape), np.zeros(x.shape, bool))
    if not known.all() or not np.isfinite(water).any():
        return None
    wet = np.isfinite(water)
    label, n = ndimage.label(wet, np.ones((3, 3)))
    size = np.bincount(label.ravel())
    size[0] = 0
    wet = label == int(size.argmax())
    i, j = np.nonzero(wet)
    course = np.column_stack([x[i, j], z[i, j]])
    height = water[i, j]
    near = np.hypot(*(course - here).T) < 1.15 * cell
    if near.sum() < 4:
        return None
    best = []
    along = np.arange(15.0, CREST, 10.0)
    for c, y in list(zip(course[near], height[near]))[::4]:
        close = np.hypot(*(course - c).T) < 150.0
        d = course[close] - c
        e = height[close]
        if len(d) < 6:
            continue
        # downstream: where its level falls
        slope, *_ = np.linalg.lstsq(np.column_stack([d, np.ones(len(d))]), e, rcond=None)
        fall = -slope[:2]
        if np.hypot(*fall) < 1e-6:
            continue
        fall /= np.hypot(*fall)
        for turn in np.radians(np.arange(-40.0, 41.0, 10.0)):
            out = np.array([fall[0] * np.cos(turn) - fall[1] * np.sin(turn), fall[0] * np.sin(turn) + fall[1] * np.cos(turn)])
            axis = np.array([out[1], -out[0]])
            walls = [L.height(c + s * along[:, None] * axis) for s in (1.0, -1.0)]
            for less in (0.0, 8.0, 16.0, 24.0):
                level = site["level"] - less
                if level - y < 0.75 * HEIGHTS[-1]:
                    continue
                ends = []
                for w in walls:
                    up = w >= level + OVER + 1.0
                    good = up & np.r_[up[1:], False] & np.r_[up[2:], False, False] & np.r_[up[3:], False, False, False]
                    p = np.nonzero(good)[0]
                    ends.append(along[p[0]] if len(p) else np.inf)
                crest = ends[0] + ends[1]
                if crest <= CREST:
                    best.append((crest / (level - y) + 0.05 * less, tuple(c + 0.5 * (ends[0] - ends[1]) * axis), tuple(out), crest, float(level), float(y), float(0.5 * (ends[1] - ends[0]))))
                    break
    lo = np.maximum((np.argwhere(plan).min(0) - 2) * k, 0)
    hi = np.minimum((np.argwhere(plan).max(0) + 3) * k, L.n)
    box = np.s_[lo[0]:hi[0], lo[1]:hi[1]]
    g = L.g[L.around:L.around + L.n, L.around:L.around + L.n][box]
    allowed = ndimage.binary_dilation(plan, np.ones((3, 3)))
    allowed = np.repeat(np.repeat(allowed, k, 0), k, 1)[box]
    rows, cols = np.meshgrid(np.arange(lo[0], hi[0]), np.arange(lo[1], hi[1]), indexing="ij")
    px, pz = L.place(rows, cols)
    tried = []
    for _, c, out, crest, level, bed, river in sorted(best):
        if any(np.hypot(c[0] - o[0], c[1] - o[1]) < 90.0 for o in tried):
            continue
        tried.append(c)
        if len(tried) > 12:
            break
        c, out = np.array(c), np.array(out)
        s = (px - c[0]) * out[0] + (pz - c[1]) * out[1]
        w = np.abs((px - c[0]) * out[1] - (pz - c[1]) * out[0])
        wall = (np.abs(s) < 0.85 * L.m) & (w < 0.5 * crest + 1.5 * L.m)
        label, _ = ndimage.label((g < level + SPILL) & ~wall, np.ones((3, 3)))
        behind = np.hypot(px - c[0] + out[0] * 150.0, pz - c[1] + out[1] * 150.0)
        ids = label[(behind < 110.0) & (s < 0.0) & (g < level)]
        ids = ids[ids > 0]
        if not len(ids):
            continue
        lake = label == np.bincount(ids).argmax()
        if lake[0].any() or lake[-1].any() or lake[:, 0].any() or lake[:, -1].any() or (lake & (s > 0.0) & (np.hypot(px - c[0], pz - c[1]) < 0.5 * crest + 200.0)).any():
            continue
        if (lake & ~allowed).sum() > 0.04 * lake.sum():
            continue
        lake &= g < level
        if not AREA[0] * 0.6 < lake.sum() * L.m ** 2 / 1e6 < 1.5 * AREA[1]:
            continue
        break
    else:
        return None
    far = ndimage.distance_transform_edt(~lake) * L.m
    shut = (far < 3.0 * L.m) | (np.hypot(np.maximum(np.maximum(-s - 60.0, s - THICK[0] - (level + OVER - bed) - 60.0), 0.0), np.maximum(w - 0.5 * crest - 40.0, 0.0)) < 1.0)
    part = L.mult[box]
    part[shut] = 0.0
    L.flooded[box] |= far < 2.0 * L.m
    # on the blocks' own samples
    i0, j0 = L.i0 + 2.0 * (L.around + lo[0]), L.j0 + 2.0 * (L.around + lo[1])  # native px of its first sample
    keep = np.argwhere(far < RING + 2.0 * L.m)
    a0, b0 = int(np.floor(i0 + 2.0 * keep[:, 0].min())), int(np.floor(j0 + 2.0 * keep[:, 1].min()))
    n = max(int(np.ceil(i0 + 2.0 * keep[:, 0].max())) - a0, int(np.ceil(j0 + 2.0 * keep[:, 1].max())) - b0) + 1
    u, v = np.meshgrid((a0 + np.arange(n) - i0) / 2.0, (b0 + np.arange(n) - j0) / 2.0, indexing="ij")
    out_ = ndimage.map_coordinates(far, [u, v], order=1, mode="constant", cval=1e6)
    thick = THICK[0] + THICK[1] * (level + OVER - bed + 3.0)
    middle = c + 0.5 * thick * out
    row = (middle[0] - c[0], middle[1] - c[1], float(np.arctan2(*out)), crest + 24.0, thick, level + OVER, bed - 3.0, 0)
    return {"x": float(c[0]), "z": float(c[1]), "i0": a0, "j0": b0, "level": np.full((n, n), level, dtype=np.float32), "far": out_.astype(np.float32),
            "row": row, "crest": float(crest), "river": river, "out": out, "water": float(level), "bed": float(bed), "km2": round(float(lake.sum() * L.m ** 2 / 1e6), 2)}


# --- on the samples of blocks and fine units --------------------------------------------------------------------------------

def of(places: list) -> list:
    return [v for v in places if v["function"] == FUNCTION]


def _part(v, shape, i0, j0, step, spacing):
    """The samples a dam may change: (slices, metres from its water, s, t), or None."""
    n = len(v["level"]) - 1
    a, b = max(int(np.ceil((v["i0"] - i0) / step)), 0), min(int(np.floor((v["i0"] + n - i0) / step)), shape[0] - 1)
    c, d = max(int(np.ceil((v["j0"] - j0) / step)), 0), min(int(np.floor((v["j0"] + n - j0) / step)), shape[1] - 1)
    if a > b or c > d:
        return None
    r, q = i0 + np.arange(a, b + 1) * step, j0 + np.arange(c, d + 1) * step
    i, j = np.meshgrid(r - v["i0"], q - v["j0"], indexing="ij")
    far = ndimage.map_coordinates(v["far"].astype(np.float64), [i, j], order=1)
    s, t = _frame(v, q[None, :] * spacing, -r[:, None] * spacing)
    return np.s_[a:b + 1, c:d + 1], far, s, t


def _frame(v, x, z):
    row = v["houses"][0]
    sn, cs = float(np.sin(row[2])), float(np.cos(row[2]))
    dx, dz = x - (v["x"] + float(row[0])), z - (v["z"] + float(row[1]))
    return dx * sn + dz * cs + 0.5 * float(row[4]), dx * cs - dz * sn


def ground(places: list, h: np.ndarray, i0: float, j0: float, step: float, spacing: float) -> np.ndarray:
    """h with the dams' cores, and the lakes closed where this finer ground has a gap the survey had not. h itself when nothing changes."""
    out = h
    for v in of(places):
        found = _part(v, h.shape, i0, j0, step, spacing)
        if found is None:
            continue
        at, far, s, t = found
        level, half = float(v["level"][0, 0]), 0.5 * float(v["houses"][0][3])
        part = out[at].astype(np.float64)
        high = np.clip((level - part - BANKS[0]) / (BANKS[1] - BANKS[0]), 0.0, 1.0)
        slope = CORE[2] + (CORE[1] - CORE[2]) * high
        core = level + 1.0 - np.maximum(np.maximum(s - CORE[0], 0.0) * slope, np.maximum(-s, 0.0) * 1.2)
        core = np.where((np.abs(t) < half + 5.0) & (s > -90.0) & (s < 260.0), core, -np.inf)
        ring = (far > REACH) & (far <= RING) & (part < level + 1.0) & ((s < -20.0) | (np.abs(t) > half + 60.0))
        new = np.maximum(part, core)
        new[ring] = level + 1.5
        new = new.astype(np.float32)
        if np.array_equal(new, out[at]):
            continue
        if out is h:
            out = np.array(h, dtype=np.float32)
        out[at] = new
    return out


def flood(places: list, h: np.ndarray, levels: np.ndarray | None, i0: float, j0: float, step: float, spacing: float) -> np.ndarray | None:
    """The water's levels (valleys.level_map; None: the plain sea level) with the lakes, over the ground h that ground() made. `levels` itself when nothing changes."""
    out = levels
    for v in of(places):
        found = _part(v, h.shape, i0, j0, step, spacing)
        if found is None:
            continue
        at, far, s, t = found
        level, half = float(v["level"][0, 0]), 0.5 * float(v["houses"][0][3])
        part = h[at]
        beside = (np.abs(t) < half + 5.0) & (np.abs(s) < 120.0)
        wet = (part < level) & (((far <= REACH) & (~beside | (s < 0.0))) | (beside & (s <= CORE[0]) & (s > -120.0) & (far < 200.0)))
        if not wet.any():
            continue
        old = np.zeros(part.shape, np.float32) if out is None else out[at]
        dist = ndimage.distance_transform_edt(~wet) * step
        shore = part - np.clip(valleys.SHORE_MARGIN + 0.17 * (dist - 1.0), valleys.SHORE_MARGIN, valleys.LAND_MARGIN)
        below = (np.abs(t) < half + 5.0) & (s > CORE[0]) & (s < 260.0)  # behind the wall the sheet stays as deep as it was: it would come out at the foot
        new = np.where((dist <= valleys.NEAR_WATER) & (old <= part) & ~below, np.maximum(np.minimum(shore, level), old), old)
        new = np.where(wet, np.maximum(level, old), new).astype(np.float32)
        out = np.zeros(h.shape, np.float32) if out is None else np.array(out, dtype=np.float32)
        out[at] = new
    return out


def behind(places: list, levels: np.ndarray, i0: float, j0: float, step: float, spacing: float) -> np.ndarray:
    """Finer levels taken from a block's: between its last sample of a lake and the first one behind the wall they came out in the middle, water above the foot.
    There the sheet is what it is 45 m farther down the river, if that is lower."""
    out = levels
    for v in of(places):
        found = _part(v, levels.shape, i0, j0, step, spacing)
        if found is None:
            continue
        at, _, s, t = found
        near = (np.abs(t) < 0.5 * float(v["houses"][0][3]) + 45.0) & (s > CORE[0]) & (s < CORE[0] + 60.0)
        if not near.any():
            continue
        # one sample towards more s, from the frame itself
        d = np.array([s[1, 0] - s[0, 0], s[0, 1] - s[0, 0]]) if min(s.shape) > 1 else np.zeros(2)
        d *= 45.0 / max(float((d * d).sum()), 1e-9)
        i, j = np.nonzero(near)
        i, j = i + at[0].start, j + at[1].start
        n, m = levels.shape
        down = levels[np.clip(np.rint(i + d[0]).astype(int), 0, n - 1), np.clip(np.rint(j + d[1]).astype(int), 0, m - 1)]
        out = np.array(out)
        out[i, j] = np.minimum(out[i, j], down)
    return out


def lines(places: list, rivers: list, i0: float, j0: float, spacing: float) -> list | None:
    """A block's rivers (n x 4: row, column, level, width; px from its first sample) without what lies in the lakes or under the dams; None: nothing changes."""
    changed = False
    for v in of(places):
        level, row = float(v["level"][0, 0]), v["houses"][0]
        half, thick = 0.5 * float(row[3]), float(row[4])
        n = len(v["level"]) - 1
        out = []
        for p in rivers:
            i, j = p[:, 0] + i0, p[:, 1] + j0
            far = ndimage.map_coordinates(v["far"].astype(np.float64), [i - v["i0"], j - v["j0"]], order=1, mode="constant", cval=1e6)
            s, t = _frame(v, j * spacing, -i * spacing)
            gone = (p[:, 2] < level + 0.3) & (((far <= RING) & (s < 0.0)) | ((np.abs(t) < half) & (s > -REACH * 1.5) & (s < thick + 4.0)))
            if not gone.any():
                out.append(p)
                continue
            changed = True
            label, k = ndimage.label(~gone)
            out += [p[label == e] for e in range(1, k + 1) if (label == e).sum() >= 2]
        rivers = out
    return rivers if changed else None


def places_of(v) -> tuple:
    """(row, column of its first sample, samples) that the lake and the dam may change."""
    return v["i0"], v["j0"], len(v["level"])
