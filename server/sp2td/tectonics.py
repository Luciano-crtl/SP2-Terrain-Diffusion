"""Infinite plate tectonics for the coarse conditioning map.

Two levels of cells, both seen through the same domain warp so borders are curved:

- Fine cells: a jittered-grid Voronoi diagram of size F = min(P, SubPlateKm) (P = PlateSizeKm). They are the
  pieces plates are made of. Each has its crust, continental or oceanic, from a smooth field plus a little chance, so
  continents span several cells, sit inside plates (their coasts are then passive margins, not borders) and sometimes
  cross plate borders (collisions, rifts). Each continental cell has its interior level.
- Plates: every fine cell joins the large plate whose centre is nearest in a power diagram (a jittered grid of size P,
  each centre with a weight): a few plates grow over their neighbours and many stay small, like the Earth's seven major
  plates and their minor ones. A fine cell near a large plate's border sometimes stays on its own (a microplate).

Borders are the edges between fine cells of different plates, so they zigzag at the fine scale: a spreading border
comes as ridge segments offset by transforms. Each plate drifts with its own velocity; the relative motion across a
border makes it convergent (mountains, trenches, island arcs), divergent (ridges, rifts) or transform.

Near a border the cross-sections come from the exact Voronoi edges of the three fine cells nearest the point, blended
with weights that reach zero before a cell is swapped for another (so the field is continuous). Farther away, the ocean
floor's age (its distance to a spreading ridge, which sets its depth) comes from the exact edges of the large plates'
power diagram, so the middle of a large oceanic plate is old, deep floor thousands of km from its ridge.

Everything is a pure function of (seed, settings, x, z): the same point gives the same value in every request.
Units inside: km (x east, z north). Border profiles are Earth measurements (tools/earth_calibration.py) in Earth km.
"""
from __future__ import annotations

from types import SimpleNamespace

import numpy as np

from .fastnoise import fbm, u01
from .noise import smoothstep
from .settings import WorldSettings


EARTH_KM = 7.68 / (9 * 2.0 * np.pi * 6371.0 / 360.0 / 120.0)  # game km per Earth km at horizontal scale 1
_CHUNK = 8192
_OWN = 3  # nearest fine cells a point blends between
_NB = 10  # edge slots per fine cell (Voronoi cells have ~6 neighbours, rarely more than 9)
_PAIRS = _OWN * _NB
_SLOT = np.repeat(np.arange(_OWN), _NB)  # own slot of each pair
_CDU = np.array([du for du in range(-2, 3) for dv in range(-2, 3) if (du, dv) != (0, 0)])  # neighbour candidates
_CDV = np.array([dv for du in range(-2, 3) for dv in range(-2, 3) if (du, dv) != (0, 0)])
_NB_BATCH = 2048
_DU25 = np.repeat(np.arange(-2, 3), 5)
_DV25 = np.tile(np.arange(-2, 3), 5)
_OFF = 1 << 22
_SPAN = 1 << 23
_PLATES = 3  # large plates a point blends between (by power distance)
_PCU = np.array([du for du in range(-3, 4) for dv in range(-3, 4) if (du, dv) != (0, 0)])  # plate edge candidates
_PCV = np.array([dv for du in range(-3, 4) for dv in range(-3, 4) if (du, dv) != (0, 0)])
_PNB = 20  # edge slots per large plate (a big plate among small ones has a dozen or more)

# Border belts are Earth cross-sections (hundreds of km wide). They need fine cells of at least this size (Earth km);
# smaller cells shrink every belt and the ocean floor's age-depth curve by the same factor (a miniature Earth).
BELT_ROOM_KM = 870.0
# ... but never below this factor: narrower belts with the same heights are steeper than any of the Earth's 8 km cells
# (what the model was trained on), so it would not follow them.
BELT_MIN = 0.5
WEIGHT = 1.4  # power-diagram weight of a large plate: WEIGHT * P * u ** WEIGHT_POW
WEIGHT_POW = 2.0
MICRO = 0.15  # chance that a fine cell near a large plate's border is a plate of its own
MICRO_GAP = 0.5  # ... when its centre is within this many fine cells of that border
CRUST_RANDOM = 0.5  # how much chance (against the smooth field) decides a fine cell's crust
CONT_SCALE = 1.2  # feature size of the continents' smooth field, in plate sizes
# Oceanic transforms count this much as ridge: on the Earth they offset ridge segments a few hundred km apart, so their
# floor is young; ours join segments a fine cell long.
TRANSFORM_RIDGE = 2.5
# The continental slope and rise (shelf edge down to the abyssal floor) span this many cell blends seaward of the
# crust's edge: on the Earth they take 100-250 km, not the few km of the coastline itself.
MARGIN = 3.0


def ocean_depth(x):
    """Ocean floor depth (m) at a distance x (Earth km) from its spreading ridge: ETOPO cell means against the distance
    to the nearest PB2002 ridge on oceanic crust (CRUST1.0), fitted within 50 m RMS from 0 to 4000 km."""
    return -2824.0 - 1474.0 * (1.0 - np.exp(-x / 302.0)) - 1150.0 * (1.0 - np.exp(-x / 3500.0))


def _cell_key(ix, iy):
    return (np.asarray(ix, dtype=np.int64) + _OFF) * _SPAN + (np.asarray(iy, dtype=np.int64) + _OFF)


def _unique_cells(ix, iy):
    """Distinct lattice cells of (ix, iy) arrays: their indices and where each input element points."""
    uk, inv = np.unique(_cell_key(ix, iy).ravel(), return_inverse=True)
    return uk // _SPAN - _OFF, uk % _SPAN - _OFF, inv.reshape(np.shape(ix))


def _pick(a, i):
    """a[i[n], n] for (K, N) a and (N,) i."""
    return np.take_along_axis(a, i[None], axis=0)[0]


class Tectonics:
    def __init__(self, seed: int, settings: WorldSettings):
        self.seed = int(seed) & 0x7FFFFFFF
        self.s = settings
        self.P = float(settings.plate_size_km)
        self.F = float(min(self.P, settings.sub_plate_km))
        self.two_level = self.F < 0.999 * self.P
        self.activity = float(settings.tectonic_activity)
        bias = float(settings.water_bias)  # +1 = more water
        # Share of continental crust and where the coast sits in the continentality field.
        # bias 0 = the Earth (~27% land within 60 degrees of the equator); -1 = mostly land, +1 = scattered islands.
        self.p_cont = float(np.clip(0.37 - (0.27 if bias > 0 else 0.5) * bias, 0.05, 0.87))
        self.coast = 0.69 + 0.1 * bias
        # Game km per Earth km: a coarse cell of the 30 m model is ~8.34 km of the Earth it was trained on (9 ETOPO
        # 30" pixels) and 7.68 km x horizontal scale of ours. Border profiles are Earth measurements in Earth km.
        self.k = EARTH_KM * float(settings.horizontal_scale)
        # Belt scale: 1 for fine cells of BELT_ROOM_KM or more, smaller below (all belt widths x g).
        self.g = float(np.clip(self.F / self.k / BELT_ROOM_KM, BELT_MIN, 1.0))
        g = self.g
        self.border_w = float(np.clip(0.07 * self.F, 30.0 * g, 160.0))  # km: belts drawn along borders on the map
        # Cell interiors blend over this (never below ~1.3 coarse cells of the model: finer steps only alias).
        self.blend = float(np.clip(0.05 * self.F, max(30.0 * self.k * g, 10.0), 100.0 * self.k))
        # Long belts shrink with small cells (in belt units: cells below BELT_ROOM_KM count as BELT_ROOM_KM).
        self.reach = float(min(1.0, 0.6 * max(self.F / self.k, BELT_ROOM_KM) / 1100.0))
        # Lakes reserve a ring of continent around them (the giant lake is a lake, not a bay of an ocean).
        self.rings = [(z, z.size_km) for z in settings.zones if z.kind == "lake"]
        self.crust_cut = self._crust_cut()

    # --- cells and plates -------------------------------------------------------------------------------------------

    def _warp(self, xk, zk):
        """Two scales of warp: wide bends at the plate scale, and kinks every ~0.15 F so no border runs straight (km)."""
        P, F = self.P, self.F
        wx = xk + 0.22 * P * fbm(xk / (0.6 * P), zk / (0.6 * P), self.seed, 11, 3)
        wz = zk + 0.22 * P * fbm(xk / (0.6 * P) + 31.7, zk / (0.6 * P) - 12.9, self.seed, 12, 3)
        wx = wx + 0.06 * F * fbm(xk / (0.15 * F), zk / (0.15 * F), self.seed, 13, 3)
        wz = wz + 0.06 * F * fbm(xk / (0.15 * F) - 8.3, zk / (0.15 * F) + 4.4, self.seed, 14, 3)
        return wx, wz

    def _unwarp(self, wx, wz):
        """Real position of warped points (a few fixed-point steps)."""
        x, z = wx.copy(), wz.copy()
        for _ in range(6):
            ax, az = self._warp(x, z)
            x = x - (ax - wx)
            z = z - (az - wz)
        return x, z

    def _fine_centre(self, fx, fy):
        """Centre of fine cells, warped km."""
        F = self.F
        return ((fx + 0.1 + 0.8 * u01(self.seed, 1, fx, fy)) * F,
                (fy + 0.1 + 0.8 * u01(self.seed, 2, fx, fy)) * F)

    def _macro_cells(self, mx, my):
        """Centre (warped km) and power weight (km) of large plates."""
        P = self.P
        return ((mx + 0.1 + 0.8 * u01(self.seed, 41, mx, my)) * P,
                (my + 0.1 + 0.8 * u01(self.seed, 42, mx, my)) * P,
                WEIGHT * P * u01(self.seed, 43, mx, my) ** WEIGHT_POW)

    def _crust_smooth(self, cx, cy):
        c = CONT_SCALE * self.P
        return fbm(cx / c, cy / c, self.seed, 51, 4)

    def _crust_cut(self) -> float:
        """Threshold of the crust score that makes p_cont of the fine cells continental."""
        r = np.arange(-36, 36) * 3
        fx, fy = np.meshgrid(r, r)
        fx = fx.ravel()
        fy = fy.ravel()
        cx, cy = self._fine_centre(fx, fy)
        score = self._crust_smooth(cx, cy) + CRUST_RANDOM * (u01(self.seed, 52, fx, fy) - 0.5)
        return float(np.quantile(score, 1.0 - self.p_cont))

    def crust_prob(self, cx, cy):
        """Chance that a fine cell centred at (cx, cy) (warped km) is continental: the crust field without the chance."""
        return np.clip((self._crust_smooth(cx, cy) - self.crust_cut) / CRUST_RANDOM + 0.5, 0.0, 1.0)

    def _owner(self, cx, cy):
        """Large plate whose power cell holds each point (warped km), and the distance (km) to its border with the
        runner-up."""
        P = self.P
        mx = np.floor(cx / P).astype(np.int64)[None] + _DU25[:, None]
        my = np.floor(cy / P).astype(np.int64)[None] + _DV25[:, None]
        ox, oy, w = self._macro_cells(mx, my)
        pd = (cx[None] - ox) ** 2 + (cy[None] - oy) ** 2 - w ** 2
        two = np.argpartition(pd, 1, axis=0)[:2]
        p2 = np.take_along_axis(pd, two, axis=0)
        swap = p2[0] > p2[1]
        b = np.where(swap, two[1], two[0])
        c = np.where(swap, two[0], two[1])
        gap = (_pick(pd, c) - _pick(pd, b)) / (2.0 * np.maximum(
            np.hypot(_pick(ox, c) - _pick(ox, b), _pick(oy, c) - _pick(oy, b)), 1e-9))
        return _pick(mx, b), _pick(my, b), gap

    def _plate_props(self, lx, ly, kind):
        """Per plate (large: kind 0, cell (lx, ly) of the plate grid; microplate: kind 1, its fine cell): velocity,
        rank (which plate rides over the other), age of its floor far from any ridge (as a distance to the ridge,
        Earth km), border strength hash, id."""
        kind = np.asarray(kind)

        def h(salt):
            m = u01(self.seed, salt, lx, ly)
            if kind.any():
                m = np.where(kind == 1, u01(self.seed, salt + 100, lx, ly), m)
            return m

        ang = 2.0 * np.pi * h(6)
        speed = 0.25 + 0.75 * h(7)
        return {"vx": speed * np.cos(ang), "vy": speed * np.sin(ang), "rank": h(8), "age": 1200.0 + 3300.0 * h(5),
                "h": h(31), "pid": h(9)}

    def _cells(self, fx, fy) -> dict:
        """Per fine cell: crust (1 continental), interior level of a continent (m), plate label and its properties."""
        cx, cy = self._fine_centre(fx, fy)
        crust = (self._crust_smooth(cx, cy) + CRUST_RANDOM * (u01(self.seed, 52, fx, fy) - 0.5)
                 > self.crust_cut).astype(np.float64)
        level = 100.0 + 900.0 * u01(self.seed, 4, fx, fy) ** 3
        mx, my, gap = self._owner(cx, cy)
        if self.two_level:
            micro = (gap < MICRO_GAP * self.F) & (u01(self.seed, 44, fx, fy) < MICRO)
        else:
            micro = np.zeros(np.shape(fx), dtype=bool)
        kind = micro.astype(np.int64)
        lx = np.where(micro, fx, mx)
        ly = np.where(micro, fy, my)
        out = {"crust": crust, "level": level, "label": _cell_key(lx, ly) * 2 + kind, "kind": kind}
        out.update(self._plate_props(lx, ly, kind))
        return out

    def _unit_centre(self, fx, fy):
        """Centre of fine cells in fine units (warped)."""
        return fx + 0.1 + 0.8 * u01(self.seed, 1, fx, fy), fy + 0.1 + 0.8 * u01(self.seed, 2, fx, fy)

    def _neighbours(self, fx, fy) -> dict:
        """Voronoi neighbours of fine cells, exact among the 24 cells around each: per neighbour slot its lattice cell,
        the bisector (midpoint m, unit normal n toward the neighbour, direction d along it; fine units) and the part
        of it that is the edge, [t0, t1] along d. Slots past a cell's neighbours have ok = False. Shape (U, _NB)."""
        parts = [self._neighbours_batch(fx[i:i + _NB_BATCH], fy[i:i + _NB_BATCH]) for i in range(0, fx.size, _NB_BATCH)]
        return {key: np.concatenate([p[key] for p in parts]) for key in parts[0]}

    def _neighbours_batch(self, fx, fy) -> dict:
        ax, ay = self._unit_centre(fx, fy)
        lx = fx[:, None] + _CDU[None]
        ly = fy[:, None] + _CDV[None]
        cx, cy = self._unit_centre(lx, ly)
        cx = cx - ax[:, None]  # local coordinates: the cell's centre at the origin
        cy = cy - ay[:, None]
        L = np.maximum(np.hypot(cx, cy), 1e-12)
        nx = cx / L
        ny = cy / L
        mx = 0.5 * cx
        my = 0.5 * cy
        dx, dy = -ny, nx
        # Points p(t) = m + t d of the bisector nearer to the cell than to candidate e: alpha + beta t > 0.
        beta = -2.0 * (dx[:, :, None] * cx[:, None, :] + dy[:, :, None] * cy[:, None, :])
        alpha = -2.0 * (mx[:, :, None] * cx[:, None, :] + my[:, :, None] * cy[:, None, :]) + (cx * cx + cy * cy)[:, None, :]
        pos = beta > 1e-12
        neg = beta < -1e-12
        root = -alpha / np.where(pos | neg, beta, 1.0)
        lower = np.where(pos, root, -1e9)
        upper = np.where(neg, root, 1e9)
        lower = np.where(~(pos | neg) & (alpha <= 0.0), 1e9, lower)
        own = np.eye(_CDU.size, dtype=bool)[None]
        lower = np.where(own, -1e9, lower).max(axis=2)
        upper = np.where(own, 1e9, upper).min(axis=2)
        ok = upper > lower + 1e-9
        order = np.argsort(np.where(ok, L, np.inf), axis=1)[:, :_NB]
        take = lambda a: np.take_along_axis(a, order, axis=1)
        return {"fx": take(lx), "fy": take(ly), "mx": take(mx) + ax[:, None], "my": take(my) + ay[:, None],
                "nx": take(nx), "ny": take(ny), "t0": np.clip(take(lower), -3.0, 3.0),
                "t1": np.clip(take(upper), -3.0, 3.0), "ok": take(ok)}

    def _nearest(self, xk, zk):
        """The fine cell each point is in: its properties (dict of (N,) arrays) and the warped point (km)."""
        F = self.F
        wx, wz = self._warp(xk, zk)
        u = wx / F
        v = wz / F
        px = np.floor(u).astype(np.int64)[None] + _DU25[:, None]  # 5 x 5: the nearest centre can be 2 cells away
        py = np.floor(v).astype(np.int64)[None] + _DV25[:, None]
        sx, sy = self._unit_centre(px, py)
        i = np.argmin((u[None] - sx) ** 2 + (v[None] - sy) ** 2, axis=0)
        ux, uy, inv = _unique_cells(_pick(px, i), _pick(py, i))
        cells = self._cells(ux, uy)
        return {name: a[inv] for name, a in cells.items()}, wx, wz

    def _near(self, xk, zk):
        """Each point's nearest fine cells (the _OWN nearest, with blending weights wk) and, for each, every edge of it
        (_NB neighbour slots): the point's signed distance to the edge's line (s, Earth km, > 0 on the own cell's
        side), whether its projection falls on the edge (adj), whether the neighbour is another plate (diff), and the
        relative motion of the two plates across it. Pair arrays are (_OWN * _NB, N), own-cell arrays (_OWN, N).
        Each cell always sees its own edges, wherever the point is: the result is continuous."""
        F, k = self.F, self.k
        wx, wz = self._warp(xk, zk)
        u = wx / F
        v = wz / F
        N = u.size
        # The _OWN + 1 nearest centres are always within 2 cells (5 x 5 window: exact). Weights fall to zero where a
        # cell drops out of the _OWN nearest (relative to the next one), so swapping cells is continuous.
        px = np.floor(u).astype(np.int64)[None] + _DU25[:, None]
        py = np.floor(v).astype(np.int64)[None] + _DV25[:, None]
        wxu, wyu, winv = _unique_cells(px, py)
        sxu, syu = self._unit_centre(wxu, wyu)
        dist = np.hypot(u[None] - sxu[winv], v[None] - syu[winv])
        part = np.argpartition(dist, _OWN, axis=0)[:_OWN + 1]
        dp = np.take_along_axis(dist, part, axis=0)
        order = np.argsort(dp, axis=0)
        dp = np.take_along_axis(dp, order, axis=0)
        top = np.take_along_axis(part, order, axis=0)[:_OWN]
        oc = np.take_along_axis(winv, top, axis=0)  # (_OWN, N) window cells, nearest first
        def weights(width):
            g = np.exp(-((dp - dp[0]) * F / (2.0 * width)) ** 2)
            w = np.maximum(g[:_OWN] - g[_OWN], 0.0)
            return w / np.maximum(w.sum(axis=0, keepdims=True), 1e-12)

        wk = weights(self.blend)
        wkm = weights(MARGIN * self.blend)  # wider: the ocean side of continental margins (slope and rise)

        ou, oinv = np.unique(oc, return_inverse=True)
        oinv = oinv.reshape(oc.shape)
        ofx, ofy = wxu[ou], wyu[ou]
        nb = self._neighbours(ofx, ofy)
        O = ou.size
        cux, cuy, cinv = _unique_cells(np.concatenate([ofx, nb["fx"].ravel()]), np.concatenate([ofy, nb["fy"].ravel()]))
        props = self._cells(cux, cuy)
        own_c = cinv[:O][oinv]  # (_OWN, N) cell index of each own slot
        nb_c = cinv[O:].reshape(O, _NB)

        def pairs(a):  # (O, _NB) -> (_OWN * _NB, N)
            return a[oinv].transpose(0, 2, 1).reshape(_OWN * _NB, N)

        mx, my, nx, ny = pairs(nb["mx"]), pairs(nb["my"]), pairs(nb["nx"]), pairs(nb["ny"])
        ok = pairs(nb["ok"])
        nbc = pairs(nb_c)
        owc = own_c[_SLOT]
        s_f = (mx - u[None]) * nx + (my - v[None]) * ny
        tx = (u[None] - mx) * -ny + (v[None] - my) * nx
        out = np.maximum(np.maximum(pairs(nb["t0"]) - tx, tx - pairs(nb["t1"])), 0.0)
        # Past an end of the edge its belts taper over a cone (wider farther from the edge), not a wall: an island arc
        # 150 km inside the plate ends over ~80 km.
        adj = ok * (1.0 - smoothstep(0.0, 0.04 + 0.5 * np.abs(s_f), out))
        same = [nbc == own_c[i][None] for i in range(_OWN)]
        w_nb = sum(wk[i][None] * same[i] for i in range(_OWN))
        dup = np.zeros(nbc.shape, dtype=bool)
        for i in range(_OWN):
            dup |= same[i] & (_SLOT[:, None] > i)  # that edge is counted from the other cell already
        rvx = props["vx"][owc] - props["vx"][nbc]
        rvy = props["vy"][owc] - props["vy"][nbc]
        conv = (rvx * nx + rvy * ny) / 1.5  # > 0: the plates close in
        closing = smoothstep(0.1, 0.35, conv)
        opening = smoothstep(0.1, 0.35, -conv)
        shear = np.clip(np.abs(rvx * ny - rvy * nx) / 1.5, 0.0, 1.0)
        return SimpleNamespace(
            wx=wx, wz=wz, wk=wk, wkm=wkm, own={name: a[own_c] for name, a in props.items()},
            s=s_f * F / k, adj=adj, ok=ok, diff=(props["label"][owc] != props["label"][nbc]).astype(np.float64),
            w=wk[_SLOT] + w_nb, dup=dup, ca=props["crust"][owc], cb=props["crust"][nbc],
            h_o=props["h"][owc], h_n=props["h"][nbc], rank_o=props["rank"][owc], rank_n=props["rank"][nbc],
            conv=conv, closing=closing, opening=opening, shear=shear, sliding=shear * (1.0 - closing - opening))

    def _plate_edges(self, mx, my) -> dict:
        """Power-diagram edges of large plates (lattice cells mx, my), exact among the 48 plates around each: per slot
        the bisector's point m and unit normal n toward the neighbour (warped km), the edge as [t0, t1] (km) along
        d = (-ny, nx), whether the slot is an edge (ok), and what the border is: relative motion, the crust where it
        runs, how much it is a spreading ridge. Shape (U, _PNB). A plate whose cell is empty has no edges."""
        P = self.P
        U = mx.size
        ax, ay, aw = self._macro_cells(mx, my)
        lx = mx[:, None] + _PCU[None]
        ly = my[:, None] + _PCV[None]
        cx, cy, cw = self._macro_cells(lx, ly)
        cx = (cx - ax[:, None]) / P  # local plate units: the plate's centre at the origin
        cy = (cy - ay[:, None]) / P
        cw = cw / P
        a2 = (aw / P)[:, None] ** 2
        L = np.maximum(np.hypot(cx, cy), 1e-12)
        nx = cx / L
        ny = cy / L
        tn = (L * L - cw * cw + a2) / (2.0 * L)  # the power bisector crosses the line between the centres here
        bx = nx * tn
        by = ny * tn
        dx, dy = -ny, nx
        # Points p(t) = b + t d of the bisector with a lower power distance to the plate than to candidate e:
        # alpha + beta t > 0.
        beta = -2.0 * (dx[:, :, None] * cx[:, None, :] + dy[:, :, None] * cy[:, None, :])
        alpha = (cx * cx + cy * cy - cw * cw)[:, None, :] + a2[:, :, None] \
            - 2.0 * (bx[:, :, None] * cx[:, None, :] + by[:, :, None] * cy[:, None, :])
        pos = beta > 1e-12
        neg = beta < -1e-12
        root = -alpha / np.where(pos | neg, beta, 1.0)
        lower = np.where(pos, root, -1e9)
        upper = np.where(neg, root, 1e9)
        lower = np.where(~(pos | neg) & (alpha <= 0.0), 1e9, lower)
        own = np.eye(_PCU.size, dtype=bool)[None]
        lower = np.where(own, -1e9, lower).max(axis=2)
        upper = np.where(own, 1e9, upper).min(axis=2)
        ok = upper > lower + 1e-9
        order = np.argsort(np.where(ok, L, np.inf), axis=1)[:, :_PNB]
        take = lambda a: np.take_along_axis(a, order, axis=1)
        ok = take(ok)
        t0 = np.clip(take(lower), -4.0, 4.0)
        t1 = np.clip(take(upper), -4.0, 4.0)
        nx, ny = take(nx), take(ny)
        bx = take(bx) * P + ax[:, None]
        by = take(by) * P + ay[:, None]
        nlx, nly = take(lx), take(ly)
        # The border's kind, where its middle runs.
        tm = 0.5 * (t0 + t1) * P
        cr = self.crust_prob(bx - ny * tm, by + nx * tm)
        zero = np.zeros(U, dtype=np.int64)
        pa = self._plate_props(mx, my, zero)
        pc = self._plate_props(nlx, nly, np.zeros(nlx.shape, dtype=np.int64))
        rvx = pa["vx"][:, None] - pc["vx"]
        rvy = pa["vy"][:, None] - pc["vy"]
        conv = (rvx * nx + rvy * ny) / 1.5
        closing = smoothstep(0.1, 0.35, conv)
        opening = smoothstep(0.1, 0.35, -conv)
        shear = np.clip(np.abs(rvx * ny - rvy * nx) / 1.5, 0.0, 1.0)
        ridge = np.clip(opening + TRANSFORM_RIDGE * shear * (1.0 - closing - opening) * (1.0 - cr) ** 2, 0.0, 1.0) \
            * (1.0 - cr * cr) * ok
        return {"bx": bx, "by": by, "nx": nx, "ny": ny, "t0": t0 * P, "t1": t1 * P, "ok": ok, "conv": conv,
                "shear": shear, "cont2": cr, "ridge": ridge,
                "over": (pa["rank"][:, None] > pc["rank"]).astype(np.float64), "age": pa["age"], "has": ok.any(axis=1)}

    def _far(self, wx, wz):
        """Large-plate geometry at warped points: the ocean floor's age (Earth km from the nearest spreading ridge of
        the plate, or the plate's own age), blended between the nearest plates near their borders so it is continuous;
        and the nearest border of the plate the point is in (km) with its kind."""
        P, F, k = self.P, self.F, self.k
        mx = np.floor(wx / P).astype(np.int64)[None] + _DU25[:, None]
        my = np.floor(wz / P).astype(np.int64)[None] + _DV25[:, None]
        ux, uy, idx = _unique_cells(mx, my)
        cx, cy, w = self._macro_cells(ux, uy)
        pd = (wx[None] - cx[idx]) ** 2 + (wz[None] - cy[idx]) ** 2 - w[idx] ** 2
        # The _PLATES + 1 lowest power distances. Plates outside the 5 x 5 window are always > 0.4 P farther than
        # the owner (beyond the blend), so the weights are exact.
        part = np.argpartition(pd, _PLATES, axis=0)[:_PLATES + 1]
        pp = np.take_along_axis(pd, part, axis=0)
        order = np.argsort(pp, axis=0)
        pp = np.take_along_axis(pp, order, axis=0)
        gi = np.take_along_axis(np.take_along_axis(idx, part, axis=0), order, axis=0)  # nearest first
        g = 1.0 - smoothstep(0.0, 0.35 * F, (pp - pp[0]) / (2.0 * P))  # ~ km past the border with the owner
        wj = np.maximum(g[:_PLATES] - g[_PLATES], 0.0)

        need = np.unique(gi[:_PLATES])
        e = self._plate_edges(ux[need], uy[need])
        slot = np.searchsorted(need, gi[:_PLATES])  # (_PLATES, N) rows of e
        wj = wj * e["has"][slot]
        wj /= np.maximum(wj.sum(axis=0, keepdims=True), 1e-12)
        ages = np.empty(slot.shape)
        for j in range(_PLATES):
            r = slot[j]
            rx = wx[:, None] - e["bx"][r]
            rz = wz[:, None] - e["by"][r]
            nx, ny = e["nx"][r], e["ny"][r]
            t = -rx * ny + rz * nx
            out = np.maximum(np.maximum(e["t0"][r] - t, t - e["t1"][r]), 0.0)
            sd = -(rx * nx + rz * ny)  # > 0 on the plate's side
            dseg = np.where(e["ok"][r], np.hypot(sd, out), np.inf)  # km to each edge of the plate
            dist = dseg / k / self.g + (1.0 - e["ridge"][r]) ** 2 * 4000.0  # belt units (Earth km / g)
            ages[j] = np.minimum(dist.min(axis=1), e["age"][r])
            if j == 0:  # the plate the point is in: its nearest border and nearest ridge
                i = np.argmin(dseg, axis=1)
                cols = np.arange(i.size)
                nearest = {name: e[name][r][cols, i] for name in ("conv", "shear", "cont2", "over")}
                border = dseg[cols, i]
                ridge_km = np.where(e["ridge"][r] > 0.5, dseg, np.inf).min(axis=1)
        return SimpleNamespace(age=(wj * ages).sum(axis=0), border=border, ridge=ridge_km, **nearest)

    def ring_bonus(self, xk: np.ndarray, zk: np.ndarray) -> np.ndarray:
        """Continentality added around lakes: 0 far away, ~1 near the lake (so its shore is land, not open ocean)."""
        bonus = np.zeros(np.shape(xk))
        for z, size in self.rings:
            dx = np.maximum(0.0, np.maximum(z.min_x / 1000.0 - xk, xk - z.max_x / 1000.0))
            dz = np.maximum(0.0, np.maximum(z.min_z / 1000.0 - zk, zk - z.max_z / 1000.0))
            d = np.sqrt(dx * dx + dz * dz)
            bonus = np.maximum(bonus, 1.0 - smoothstep(size + 80.0, size + 300.0, d))
        return bonus

    # --- elevation --------------------------------------------------------------------------------------------------

    @staticmethod
    def _chunked(fn, xk, zk):
        xk = np.asarray(xk, dtype=np.float64)
        zk = np.asarray(zk, dtype=np.float64)
        shape = np.broadcast(xk, zk).shape
        xk = np.broadcast_to(xk, shape).ravel()
        zk = np.broadcast_to(zk, shape).ravel()
        parts = [fn(xk[i:i + _CHUNK], zk[i:i + _CHUNK]) for i in range(0, xk.size, _CHUNK)]
        if not parts:
            parts = [fn(xk, zk)]
        if isinstance(parts[0], dict):
            return {key: np.concatenate([p[key] for p in parts]).reshape(shape) for key in parts[0]}
        return np.concatenate(parts).reshape(shape)

    def elevation(self, xk, zk) -> np.ndarray:
        """Conditioning elevation (m) at points given in km."""
        return self._chunked(self._elevation, xk, zk)

    def _elevation(self, xk: np.ndarray, zk: np.ndarray) -> np.ndarray:
        F, k = self.F, self.k
        n = self._near(xk, zk)
        wk = n.wk  # blending weights of the nearest cells (continuous everywhere, also where three cells meet)
        s = n.s / self.g  # belt units: Earth km, stretched when the cells are smaller than the belts need
        ca, cb = n.ca, n.cb
        member = n.adj * n.w * n.diff * ~n.dup
        # Strength of each border (heavy-tailed: most belts are modest, a few are Himalayas), and which plate rides up.
        f = 0.4 + 2.2 * np.mod(n.h_o + n.h_n, 1.0) ** 3
        a_up = np.where(n.rank_o > n.rank_n, 1.0, -1.0)
        p = n

        # Ocean floor: depth by the distance to the nearest spreading ridge (the age-depth curve of the Earth).
        # Oceanic transforms count as part ridge: on the Earth they offset ridge segments, so their floor is young.
        # A cell's own edges give that distance exactly; a ridge farther away comes from the large plates' geometry,
        # never nearer than the cell's own border (the ridge is not inside the cell).
        ridge = (np.clip(p.opening + TRANSFORM_RIDGE * p.sliding * (1.0 - ca) * (1.0 - cb), 0.0, 1.0)
                 * (1.0 - ca * cb) * p.adj * p.diff)
        d = np.maximum(s, 0.0)
        by_cell = lambda a: a.reshape(_OWN, _NB, -1).min(axis=1)
        ridge_d = by_cell(d + (1.0 - ridge) ** 2 * 4000.0)
        border = by_cell(np.where(n.ok, d, np.inf))
        far = self._far(n.wx, n.wz)
        age = np.minimum(np.minimum(ridge_d, np.maximum(far.age[None], border)), n.own["age"])
        ocean = (wk * ocean_depth(age)).sum(axis=0)
        ocean += 220.0 * fbm(xk / (140.0 * k), zk / (140.0 * k), self.seed, 23, 4)
        # Swells and oceanic plateaus (hotspots, large igneous provinces): the Earth's ocean floor is not only its age.
        ocean += 350.0 * fbm(xk / (700.0 * k), zk / (700.0 * k), self.seed, 29, 3)
        ocean += 2200.0 * smoothstep(0.35, 0.85, fbm(xk / (900.0 * k), zk / (900.0 * k), self.seed, 30, 4)) ** 2

        # Continents: cell level, regional relief and a few broad highlands (the Earth's interiors are mostly low,
        # with a long tail of plateaus).
        land = (wk * n.own["level"]).sum(axis=0)
        land += 260.0 * fbm(xk / (110.0 * k), zk / (110.0 * k), self.seed, 22, 5)
        high = smoothstep(0.2, 0.7, fbm(xk / (700.0 * k), zk / (700.0 * k), self.seed, 26, 3))
        land += 4000.0 * high ** 2
        land = np.maximum(land, 15.0)

        # Coasts are not plate borders: continents end in a shelf and break up into islands, with noise.
        cont = (wk * n.own["crust"]).sum(axis=0)
        # Water on continental crust is an inland or marginal sea (a few hundred metres), not abyssal ocean.
        ocean += (-380.0 + 250.0 * fbm(xk / (200.0 * k), zk / (200.0 * k), self.seed, 28, 3) - ocean) * cont ** 2
        cw = max(0.3 * F, 40.0 * k)  # coast noise scale: finer than a few model cells it is only speckle
        extra = (0.75 * fbm(xk / cw, zk / cw, self.seed, 21, 6, gain=0.55)
                 + 0.9 * self.ring_bonus(xk, zk))
        cont = cont + extra
        cont_m = (n.wkm * n.own["crust"]).sum(axis=0) + extra  # reaches farther out to sea
        shelf = -120.0 + 50.0 * fbm(xk / (60.0 * k), zk / (60.0 * k), self.seed, 27, 3)
        c0 = self.coast
        # Shelf edge where the coast's own field says; the slope and rise below it from the wider field.
        elev = ocean + (shelf - ocean) * np.maximum(smoothstep(c0 - 0.24, c0 - 0.02, cont),
                                                    smoothstep(c0 - 0.24, c0 - 0.02, cont_m))
        elev += (land - elev) * smoothstep(c0 + 0.06, c0 + 0.15, cont)

        # Borders, measured on the Earth (tools/earth_calibration.py): median cross-sections by kind.
        act = self.activity
        along = 0.8 + 0.4 * fbm(xk / (300.0 * k), zk / (300.0 * k), self.seed, 24, 3)
        R = self.reach
        fault = None
        # Uplifts and depressions of several borders do not stack (two belts meeting make one range, not a double one):
        # the strongest of each sign wins. Blends toward a target (trenches, forearcs) act on the elevation directly.
        rise = np.zeros_like(elev)
        sink = np.zeros_like(elev)
        # Blends toward a target are combined without an order (the order of the pairs changes where cells swap):
        # the joint strength 1 - prod(1 - a), toward the a-weighted mean of the targets.
        keep = np.ones_like(elev)
        a_sum = np.zeros_like(elev)
        at_sum = np.zeros_like(elev)

        def add(c):
            np.maximum(rise, c, out=rise)
            np.minimum(sink, c, out=sink)

        def toward(a, target):
            nonlocal keep, a_sum, at_sum
            keep = keep * (1.0 - a)
            a_sum = a_sum + a
            at_sum = at_sum + a * target

        for q in range(_PAIRS):
            m = member[q]
            if not (m > 1e-3).any():
                continue
            sp, cl, op = s[q], p.closing[q], p.opening[q]
            cc = ca[q] * cb[q]
            oo = (1.0 - ca[q]) * (1.0 - cb[q])
            co = 1.0 - cc - oo
            amp = m * act * along * f[q]
            su = a_up[q] * sp  # > 0 on the upper plate
            if (cc * cl).any():  # continental collision: plateau on the upper plate, foreland basin on the lower
                # (its strength's tail is cut: a few Tibets, not one per collision)
                # (a narrow belt, from small sub-plates, is lower: thickened crust needs room to stand high)
                up = 4800.0 * self.g ** 0.25 * smoothstep(0.0, 150.0, su) * (1.0 - smoothstep(400.0 * R, 1100.0 * R, su))
                down = -250.0 * smoothstep(0.0, -60.0, su) * (1.0 - smoothstep(-150.0, -400.0, su))
                add(np.minimum(amp, m * act * along * 1.2) * cc * cl * np.where(su >= 0.0, up, down))
            if (co * cl).any():  # ocean under continent: trench, forearc rising to the coast, a range inland
                sc = np.where(ca[q] > 0.5, sp, -sp)  # > 0 on the continent
                target = np.where(sc < 0.0, -4150.0 - 600.0 * np.exp(-(sc / 28.0) ** 2),
                                  -4750.0 + 4790.0 * (1.0 - np.exp(-np.maximum(sc / 55.0, 0.0) ** 1.6)))
                lam = np.where(sc < 0.0, 1.0 - smoothstep(-150.0, -300.0, sc), 1.0 - smoothstep(110.0, 230.0, sc))
                toward(np.clip(m * min(act, 1.5) * co * cl * lam, 0.0, 1.0), target)
                add(amp * co * cl * 320.0 * np.exp(-((sc - 290.0) / 90.0) ** 2))
            if (oo * cl).any():  # ocean under ocean: deep trench, island arc on the upper plate
                lam = np.exp(-(su / np.where(su < 0.0, 42.0, 26.0)) ** 2)
                toward(np.clip(m * min(act, 1.5) * oo * cl * lam, 0.0, 1.0), -7000.0)
                # island arc; old floor going down on the lower plate, young back-arc basins behind the arc
                add(amp * oo * cl * 3700.0 * np.exp(-((su - 120.0) / 70.0) ** 2)
                    + m * act * oo * cl * np.where(
                        su < 0.0, -800.0 * smoothstep(-60.0, -300.0, su),
                        700.0 * smoothstep(150.0, 300.0, su) * (1.0 - smoothstep(800.0 * R, 1500.0 * R, su))))
            if (cc * op).any():  # continental rift: axial valley and raised shoulders
                add(m * act * along * cc * op * -370.0 * np.exp(-(sp / 90.0) ** 2))
                add(m * act * along * cc * op * 350.0 * np.exp(-((np.abs(sp) - 250.0) / 130.0) ** 2))
            if (p.sliding[q] > 0.0).any():  # transforms: a low strip on land, fracture relief at sea
                if fault is None:
                    fault = fbm(xk / (40.0 * k), zk / (40.0 * k), self.seed, 25, 3)
                add(m * act * p.sliding[q] * np.exp(-(sp / 80.0) ** 2) * (cc * -190.0 + (1.0 - cc) * 300.0 * fault))
        elev += (1.0 - keep) * (at_sum / np.maximum(a_sum, 1e-12) - elev)
        elev += rise + sink
        # The Earth's highest 8 km cells are ~6 km (Tibet); the deepest ~-9 km (trenches).
        elev = np.where(elev > 4500.0, 4500.0 + 2000.0 * np.tanh((elev - 4500.0) / 2000.0), elev)
        elev = np.where(elev < -7500.0, -7500.0 - 1500.0 * np.tanh((-7500.0 - elev) / 1500.0), elev)
        return elev

    # --- for the in-game map and the calibration ---------------------------------------------------------------------

    def plates_view(self, xk, zk) -> dict:
        """Per point: the plate (id in [0, 1)), the crust here (cont) and across the nearest border (cont2), the
        distance (km) to the nearest border, that border's motion (conv > 0 converging, < 0 diverging; shear), whether
        this side rides over the other (over), and the distance (km) to the nearest spreading ridge."""
        return self._chunked(self._view, xk, zk)

    def _view(self, xk, zk) -> dict:
        k = self.k
        n = self._near(xk, zk)
        # The cell the point is in (own slot 0): its edges with other plates, exact; beyond its own border, the
        # large plates' geometry.
        s0 = n.s[:_NB] * k  # game km, > 0 inside
        valid = (n.adj[:_NB] > 0.5) & (n.diff[:_NB] > 0.5)
        dn = np.where(valid, np.maximum(s0, 0.0), np.inf)
        j = np.argmin(dn, axis=0)
        cols = np.arange(j.size)
        d_near = dn[j, cols]
        conv0, ca0, cb0 = n.conv[:_NB], n.ca[:_NB], n.cb[:_NB]
        ridge = valid & (conv0 < -0.25) & (ca0 < 0.5) & (cb0 < 0.5)
        r_near = np.where(ridge, np.maximum(s0, 0.0), np.inf).min(axis=0)
        border0 = np.where(n.ok[:_NB], np.maximum(s0, 0.0), np.inf).min(axis=0)
        far = self._far(n.wx, n.wz)
        d_far = np.maximum(far.border, border0)
        use = d_near <= d_far
        return {
            "id": n.own["pid"][0],
            "cont": n.own["crust"][0],
            "cont2": np.where(use, cb0[j, cols], far.cont2),
            "over": np.where(use, (n.rank_o[:_NB][j, cols] > n.rank_n[:_NB][j, cols]).astype(np.float64), far.over),
            "border_km": np.minimum(d_near, d_far),
            "ridge_km": np.minimum(r_near, np.maximum(far.ridge, border0)),
            "conv": np.clip(np.where(use, conv0[j, cols], far.conv), -1.0, 1.0),
            "shear": np.where(use, n.shear[:_NB][j, cols], far.shear),
        }

    def plate_centres(self, x0: float, x1: float, z0: float, z1: float) -> list:
        """Plates whose centre is in the box (km, with a margin): approximate real position, velocity (unit-free,
        east/north), crust at the centre, id, size (km, for drawing)."""
        out = []
        for size, micro in ((self.P, False), (self.F, True)):
            if micro and not self.two_level:
                continue
            m = 0.6 * size
            cu = np.arange(int(np.floor((x0 - m) / size)) - 1, int(np.floor((x1 + m) / size)) + 2)
            cv = np.arange(int(np.floor((z0 - m) / size)) - 1, int(np.floor((z1 + m) / size)) + 2)
            if cu.size * cv.size > 4000:
                continue
            px, py = np.meshgrid(cu, cv)
            px = px.ravel()
            py = py.ravel()
            if micro:
                cells = self._cells(px, py)
                keep = cells["kind"] == 1
                cx, cz = self._fine_centre(px, py)
            else:
                cx, cz, _ = self._macro_cells(px, py)
                cells = self._plate_props(px, py, np.zeros(px.shape, dtype=np.int64))
                keep = np.ones(px.shape, dtype=bool)
            if not keep.any():
                continue
            x, z = self._unwarp(cx, cz)
            keep &= (x >= x0 - m) & (x <= x1 + m) & (z >= z0 - m) & (z <= z1 + m)
            if not keep.any():
                continue
            here_cell, _, _ = self._nearest(x[keep], z[keep])
            here = here_cell["label"]
            crust = here_cell["crust"]
            label = cells["label"][keep] if micro else _cell_key(px[keep], py[keep]) * 2
            ii = np.nonzero(keep)[0]
            for t, i in enumerate(ii):
                if here[t] != label[t]:
                    continue  # a large plate that lost its middle to bigger neighbours: no arrow
                out.append({"x": float(x[i]), "z": float(z[i]), "vx": float(cells["vx"][i]),
                            "vz": float(cells["vy"][i]), "cont": bool(crust[t] > 0.5), "id": float(cells["pid"][i]),
                            "size": float(size)})
        return out

    def plate_id(self, xk, zk) -> np.ndarray:
        """A number per plate (for previews)."""
        xk = np.asarray(xk, dtype=np.float64).ravel()
        zk = np.asarray(zk, dtype=np.float64).ravel()
        return self._nearest(xk, zk)[0]["pid"]

    def plate_label(self, xk, zk) -> np.ndarray:
        """The plate each point is on (int64 label: equal labels = same plate)."""
        xk = np.asarray(xk, dtype=np.float64).ravel()
        zk = np.asarray(zk, dtype=np.float64).ravel()
        out = np.empty(xk.size, dtype=np.int64)
        for i in range(0, xk.size, _CHUNK):
            out[i:i + _CHUNK] = self._nearest(xk[i:i + _CHUNK], zk[i:i + _CHUNK])[0]["label"]
        return out
