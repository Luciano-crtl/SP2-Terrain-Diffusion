"""Infinite plate tectonics for the coarse conditioning map.

Plates are a jittered-grid Voronoi diagram (one plate per PlateSizeKm cell, its centre hashed from the cell and the
seed) seen through a domain warp, so borders are curved. Each plate is continental or oceanic and drifts with its own
velocity; the relative motion across a border makes it convergent (mountains, trenches, island arcs), divergent
(mid-ocean ridges, rift valleys) or transform (broken ridges). The result is an elevation in metres at any point,
in the range of the model's conditioning (ETOPO-like: oceans around -4000 m, land a few hundred metres with ranges).

Everything is a pure function of (seed, settings, x, z): the same point gives the same value in every request.
Units inside: km (x east, z north).
"""
from __future__ import annotations

import numpy as np

from .noise import fbm, smoothstep, u01
from .settings import WorldSettings


EARTH_KM = 7.68 / (9 * 2.0 * np.pi * 6371.0 / 360.0 / 120.0)  # game km per Earth km at horizontal scale 1
_CHUNK = 8192
_PAIRS = 36
_PAIR_A = np.array([a for a in range(9) for b in range(a + 1, 9)])
_PAIR_B = np.array([b for a in range(9) for b in range(a + 1, 9)])
_PAIR_OTHER = np.array([[c not in (a, b) for c in range(9)] for a, b in zip(_PAIR_A, _PAIR_B)])


def ocean_depth(x):
    """Ocean floor depth (m) at a distance x (Earth km) from its spreading ridge: ETOPO cell means against the distance
    to the nearest PB2002 ridge on oceanic crust (CRUST1.0), fitted within 50 m RMS from 0 to 4000 km."""
    return -2824.0 - 1474.0 * (1.0 - np.exp(-x / 302.0)) - 1150.0 * (1.0 - np.exp(-x / 3500.0))


class Tectonics:
    def __init__(self, seed: int, settings: WorldSettings):
        self.seed = int(seed) & 0x7FFFFFFF
        self.s = settings
        self.P = float(settings.plate_size_km)
        self.activity = float(settings.tectonic_activity)
        bias = float(settings.water_bias)  # +1 = more water
        # Share of continental plates and where the coast sits in the continentality field.
        # bias 0 = the Earth (~27% land within 60 degrees of the equator); -1 = mostly land, +1 = scattered islands.
        self.p_cont = float(np.clip(0.30 - (0.24 if bias > 0 else 0.5) * bias, 0.05, 0.84))
        self.coast = 0.55 + 0.1 * bias
        self.border_w = float(np.clip(0.07 * self.P, 30.0, 160.0))  # km: belts drawn along borders on the map
        # Game km per Earth km: a coarse cell of the 30 m model is ~8.34 km of the Earth it was trained on (9 ETOPO
        # 30" pixels) and 7.68 km x horizontal scale of ours. Border profiles are Earth measurements in Earth km.
        self.k = EARTH_KM * float(settings.horizontal_scale)
        self.blend = float(np.clip(0.05 * self.P, 30.0 * self.k, 100.0 * self.k))  # plate interiors blend over this
        self.reach = float(min(1.0, 0.6 * self.P / self.k / 1100.0))  # long belts shrink with small plates
        # Lakes reserve a ring of continent around them (the giant lake is a lake, not a bay of an ocean).
        self.rings = [(z, z.size_km) for z in settings.zones if z.kind == "lake"]

    # --- plates ---------------------------------------------------------------------------------------------------

    def _warp(self, xk, zk):
        """Two scales of warp: wide bends of the plates, and kinks every ~0.15 P so no border runs straight (km)."""
        P = self.P
        wx = xk + 0.22 * P * fbm(xk / (0.6 * P), zk / (0.6 * P), self.seed, 11, 3)
        wz = zk + 0.22 * P * fbm(xk / (0.6 * P) + 31.7, zk / (0.6 * P) - 12.9, self.seed, 12, 3)
        wx = wx + 0.06 * P * fbm(xk / (0.15 * P), zk / (0.15 * P), self.seed, 13, 3)
        wz = wz + 0.06 * P * fbm(xk / (0.15 * P) - 8.3, zk / (0.15 * P) + 4.4, self.seed, 14, 3)
        return wx, wz

    def _plates(self, xk: np.ndarray, zk: np.ndarray):
        """The nine plates around each point: cells (px, py), centres (sx, sy) in plate units, shape (9, N); the
        warped point (u, v) in plate units; how much farther than the nearest each centre is; the nearest's index."""
        P = self.P
        wx, wz = self._warp(xk, zk)
        u = wx / P
        v = wz / P
        cu = np.floor(u).astype(np.int64)
        cv = np.floor(v).astype(np.int64)
        offs = [(du, dv) for du in (-1, 0, 1) for dv in (-1, 0, 1)]
        px = np.stack([cu + du for du, dv in offs])
        py = np.stack([cv + dv for du, dv in offs])
        sx = px + 0.1 + 0.8 * u01(self.seed, 1, px, py)
        sy = py + 0.1 + 0.8 * u01(self.seed, 2, px, py)
        dist = np.sqrt((u[None] - sx) ** 2 + (v[None] - sy) ** 2)
        near = np.argmin(dist, axis=0)
        extra = dist - np.take_along_axis(dist, near[None], axis=0)
        return u, v, px, py, sx, sy, extra, near

    def _props(self, px, py):
        """Per plate: continental or not, interior level of a continent (m), age of an ocean floor far from any ridge
        (as a distance to the ridge, Earth km), velocity, rank (which plate rides over the other)."""
        cont = (u01(self.seed, 3, px, py) < self.p_cont).astype(np.float64)
        level = 60.0 + 420.0 * u01(self.seed, 4, px, py) ** 1.5
        age = 1500.0 + 3500.0 * u01(self.seed, 5, px, py)
        ang = 2.0 * np.pi * u01(self.seed, 6, px, py)
        speed = 0.25 + 0.75 * u01(self.seed, 7, px, py)
        rank = u01(self.seed, 8, px, py)
        return cont, level, age, speed * np.cos(ang), speed * np.sin(ang), rank

    def ring_bonus(self, xk: np.ndarray, zk: np.ndarray) -> np.ndarray:
        """Continentality added around lakes: 0 far away, ~1 near the lake (so its shore is land, not open ocean)."""
        bonus = np.zeros(np.shape(xk))
        for z, size in self.rings:
            dx = np.maximum(0.0, np.maximum(z.min_x / 1000.0 - xk, xk - z.max_x / 1000.0))
            dz = np.maximum(0.0, np.maximum(z.min_z / 1000.0 - zk, zk - z.max_z / 1000.0))
            d = np.sqrt(dx * dx + dz * dz)
            bonus = np.maximum(bonus, 1.0 - smoothstep(size + 80.0, size + 300.0, d))
        return bonus

    def elevation(self, xk, zk) -> np.ndarray:
        """Conditioning elevation (m) at points given in km."""
        xk = np.asarray(xk, dtype=np.float64)
        zk = np.asarray(zk, dtype=np.float64)
        shape = np.broadcast(xk, zk).shape
        xk = np.broadcast_to(xk, shape).ravel()
        zk = np.broadcast_to(zk, shape).ravel()
        out = np.empty(xk.shape)
        for i in range(0, xk.size, _CHUNK):
            out[i:i + _CHUNK] = self._elevation(xk[i:i + _CHUNK], zk[i:i + _CHUNK])
        return out.reshape(shape)

    def _elevation(self, xk: np.ndarray, zk: np.ndarray) -> np.ndarray:
        P, k = self.P, self.k
        u, v, px, py, sx, sy, extra, near = self._plates(xk, zk)
        cont_k, level_k, age_k, vx_k, vy_k, rank_k = self._props(px, py)  # (9, N) each

        # Plate interiors: weights over all nine nearby plates by how much farther their centre is than the nearest
        # one's (continuous everywhere, also where three plates meet).
        wk = np.exp(-(extra * P / (2.0 * self.blend)) ** 2)
        wk /= wk.sum(axis=0, keepdims=True)

        # Every pair of the nine plates is a possible border: the point's signed distance to their bisector (Earth
        # km, > 0 on a's side), whether that bisector really is their border there (adjacency at the foot point),
        # and the relative motion across it.
        ia, ib = _PAIR_A, _PAIR_B
        nx = sx[ib] - sx[ia]
        ny = sy[ib] - sy[ia]
        nl = np.maximum(np.hypot(nx, ny), 1e-9)
        nx /= nl
        ny /= nl
        s_pu = (0.5 * (sx[ia] + sx[ib]) - u[None]) * nx + (0.5 * (sy[ia] + sy[ib]) - v[None]) * ny
        s = s_pu * P / k
        qx = u[None] + nx * s_pu
        qy = v[None] + ny * s_pu
        dq = np.hypot(qx[:, None, :] - sx[None], qy[:, None, :] - sy[None])  # (36, 9, N)
        dqa = np.hypot(qx - sx[ia], qy - sy[ia])
        other = np.where(_PAIR_OTHER[:, :, None], dq, np.inf).min(axis=1)
        adj = smoothstep(-0.01, 0.03, other - dqa)
        rvx = vx_k[ia] - vx_k[ib]
        rvy = vy_k[ia] - vy_k[ib]
        conv = (rvx * nx + rvy * ny) / 1.5  # > 0: the plates close in
        closing = smoothstep(0.1, 0.35, conv)
        opening = smoothstep(0.1, 0.35, -conv)
        sliding = np.clip(np.abs(rvx * ny - rvy * nx) / 1.5, 0.0, 1.0) * (1.0 - closing - opening)
        ca, cb = cont_k[ia], cont_k[ib]
        member = adj * (wk[ia] + wk[ib])
        # Strength of each border (heavy-tailed: most belts are modest, a few are Himalayas), and which plate rides up.
        h = u01(self.seed, 31, px, py)
        f = 0.4 + 2.2 * np.mod(h[ia] + h[ib], 1.0) ** 3
        a_up = np.where(rank_k[ia] > rank_k[ib], 1.0, -1.0)

        # Ocean floor: depth by the distance to the plate's nearest spreading ridge (the age-depth curve of the Earth),
        # plates with no ridge nearby are old floor.
        # Oceanic transforms count as part ridge: on the Earth they offset ridge segments, so their floor is young.
        ridge = np.clip(opening + 0.85 * sliding * (1.0 - ca) * (1.0 - cb), 0.0, 1.0) * (1.0 - ca * cb) * adj
        age = age_k.copy()
        reach = np.maximum(s, 0.0) + (1.0 - ridge) ** 2 * 4000.0
        back = np.maximum(-s, 0.0) + (1.0 - ridge) ** 2 * 4000.0
        for p in range(_PAIRS):
            age[ia[p]] = np.minimum(age[ia[p]], reach[p])
            age[ib[p]] = np.minimum(age[ib[p]], back[p])
        ocean = (wk * ocean_depth(age)).sum(axis=0)
        ocean += 220.0 * fbm(xk / (140.0 * k), zk / (140.0 * k), self.seed, 23, 4)

        # Continents: plate level, regional relief and a few broad highlands (the Earth's interiors are mostly low,
        # with a long tail of plateaus).
        land = (wk * level_k).sum(axis=0)
        land += 260.0 * fbm(xk / (110.0 * k), zk / (110.0 * k), self.seed, 22, 5)
        high = smoothstep(0.25, 0.75, fbm(xk / (700.0 * k), zk / (700.0 * k), self.seed, 26, 3))
        land += 3000.0 * high ** 2
        land = np.maximum(land, 15.0)

        # Coasts are not plate borders: continents spill over onto oceanic plates and break up into islands, with a
        # shelf in front of them.
        cont = (wk * cont_k).sum(axis=0)
        # Water on a continental plate is an inland or marginal sea (a few hundred metres), not abyssal ocean.
        ocean += (-380.0 + 250.0 * fbm(xk / (200.0 * k), zk / (200.0 * k), self.seed, 28, 3) - ocean) * cont ** 2
        cont = (cont + 0.75 * fbm(xk / (0.3 * P), zk / (0.3 * P), self.seed, 21, 6, gain=0.55)
                + 0.9 * self.ring_bonus(xk, zk))
        shelf = -120.0 + 50.0 * fbm(xk / (60.0 * k), zk / (60.0 * k), self.seed, 27, 3)
        c0 = self.coast
        elev = ocean + (shelf - ocean) * smoothstep(c0 - 0.24, c0 - 0.02, cont)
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

        def add(c):
            np.maximum(rise, c, out=rise)
            np.minimum(sink, c, out=sink)

        for p in range(_PAIRS):
            m = member[p]
            if not (m > 1e-3).any():
                continue
            sp, cl, op = s[p], closing[p], opening[p]
            cc = ca[p] * cb[p]
            oo = (1.0 - ca[p]) * (1.0 - cb[p])
            co = 1.0 - cc - oo
            amp = m * act * along * f[p]
            su = a_up[p] * sp  # > 0 on the upper plate
            if (cc * cl).any():  # continental collision: plateau on the upper plate, foreland basin on the lower
                up = 2000.0 * smoothstep(0.0, 150.0, su) * (1.0 - smoothstep(400.0 * R, 1100.0 * R, su))
                down = -250.0 * smoothstep(0.0, -60.0, su) * (1.0 - smoothstep(-150.0, -400.0, su))
                add(amp * cc * cl * np.where(su >= 0.0, up, down))
            if (co * cl).any():  # ocean under continent: trench, forearc rising to the coast, a range inland
                sc = np.where(ca[p] > 0.5, sp, -sp)  # > 0 on the continent
                target = np.where(sc < 0.0, -4150.0 - 600.0 * np.exp(-(sc / 28.0) ** 2),
                                  -4750.0 + 4790.0 * (1.0 - np.exp(-np.maximum(sc / 55.0, 0.0) ** 1.6)))
                lam = np.where(sc < 0.0, 1.0 - smoothstep(-150.0, -300.0, sc), 1.0 - smoothstep(110.0, 230.0, sc))
                elev += np.clip(m * min(act, 1.5) * co * cl * lam, 0.0, 1.0) * (target - elev)
                add(amp * co * cl * 560.0 * np.exp(-((sc - 290.0) / 90.0) ** 2))
            if (oo * cl).any():  # ocean under ocean: deep trench, island arc on the upper plate
                lam = np.exp(-(su / np.where(su < 0.0, 42.0, 26.0)) ** 2)
                elev += np.clip(m * min(act, 1.5) * oo * cl * lam, 0.0, 1.0) * (-7000.0 - elev)
                # island arc; old floor going down on the lower plate, young back-arc basins behind the arc
                add(amp * oo * cl * 3700.0 * np.exp(-((su - 120.0) / 70.0) ** 2)
                    + m * act * oo * cl * np.where(
                        su < 0.0, -800.0 * smoothstep(-60.0, -300.0, su),
                        700.0 * smoothstep(150.0, 300.0, su) * (1.0 - smoothstep(800.0 * R, 1500.0 * R, su))))
            if (cc * op).any():  # continental rift: axial valley and raised shoulders
                add(m * act * along * cc * op * -370.0 * np.exp(-(sp / 90.0) ** 2))
                add(m * act * along * cc * op * 350.0 * np.exp(-((np.abs(sp) - 250.0) / 130.0) ** 2))
            if (sliding[p] > 0.0).any():  # transforms: a low strip on land, fracture relief at sea
                if fault is None:
                    fault = fbm(xk / (40.0 * k), zk / (40.0 * k), self.seed, 25, 3)
                add(m * act * sliding[p] * np.exp(-(sp / 80.0) ** 2) * (cc * -190.0 + (1.0 - cc) * 300.0 * fault))
        elev += rise + sink
        # The Earth's highest 8 km cells are ~6 km (Tibet); the deepest ~-9 km (trenches).
        elev = np.where(elev > 4500.0, 4500.0 + 2000.0 * np.tanh((elev - 4500.0) / 2000.0), elev)
        elev = np.where(elev < -7500.0, -7500.0 - 1500.0 * np.tanh((-7500.0 - elev) / 1500.0), elev)
        return elev

    # --- for the in-game map ----------------------------------------------------------------------------------------

    def plates_view(self, xk, zk) -> dict:
        """Per point: the plate (id in [0, 1), continental or not), the distance (km) to the nearest border and that
        border's motion (conv > 0 converging, < 0 diverging; shear)."""
        xk = np.asarray(xk, dtype=np.float64)
        zk = np.asarray(zk, dtype=np.float64)
        shape = np.broadcast(xk, zk).shape
        xk = np.broadcast_to(xk, shape).ravel()
        zk = np.broadcast_to(zk, shape).ravel()
        P = self.P
        u, v, px, py, sx, sy, extra, near = self._plates(xk, zk)
        cont_k, _, _, vx_k, vy_k, rank_k = self._props(px, py)
        nearest = lambda a: np.take_along_axis(a, near[None], axis=0)
        s1x, s1y = nearest(sx), nearest(sy)
        nx = sx - s1x
        ny = sy - s1y
        nl = np.hypot(nx, ny)
        self_k = nl < 1e-9
        nl = np.maximum(nl, 1e-9)
        nx = nx / nl
        ny = ny / nl
        d = np.maximum(((0.5 * (s1x + sx) - u[None]) * nx + (0.5 * (s1y + sy) - v[None]) * ny) * P, 0.0)
        d = np.where(self_k, np.inf, d)
        k = np.argmin(d, axis=0)[None]
        pick = lambda a: np.take_along_axis(a, k, axis=0)[0]
        rx = nearest(vx_k)[0] - pick(vx_k)
        ry = nearest(vy_k)[0] - pick(vy_k)
        bx, by = pick(nx), pick(ny)
        # Distance to the nearest spreading ridge among the neighbours (inf when none is there): the age of the floor.
        conv_k = ((nearest(vx_k) - vx_k) * nx + (nearest(vy_k) - vy_k) * ny) / 1.5
        ridge = (conv_k < -0.25) & (cont_k < 0.5) & (nearest(cont_k) < 0.5) & ~self_k
        out = {
            "id": u01(self.seed, 9, nearest(px)[0], nearest(py)[0]),
            "cont": nearest(cont_k)[0],
            "cont2": pick(cont_k),
            "over": (nearest(rank_k)[0] > pick(rank_k)).astype(np.float64),
            "border_km": pick(d),
            "ridge_km": np.where(ridge, d, np.inf).min(axis=0),
            "conv": np.clip((rx * bx + ry * by) / 1.5, -1.0, 1.0),
            "shear": np.clip(np.abs(rx * by - ry * bx) / 1.5, 0.0, 1.0),
        }
        return {key: val.reshape(shape) for key, val in out.items()}

    def plate_centres(self, x0: float, x1: float, z0: float, z1: float) -> list:
        """Plates whose centre is in the box (km, with a margin): approximate real position (the warp inverted by a
        few fixed-point steps), velocity (unit-free, east/north), continental, id."""
        P = self.P
        m = 0.6 * P
        cu = np.arange(int(np.floor((x0 - m) / P)) - 1, int(np.floor((x1 + m) / P)) + 2)
        cv = np.arange(int(np.floor((z0 - m) / P)) - 1, int(np.floor((z1 + m) / P)) + 2)
        if cu.size * cv.size > 4000:
            return []
        px, py = np.meshgrid(cu, cv)
        px = px.ravel()
        py = py.ravel()
        cx = (px + 0.1 + 0.8 * u01(self.seed, 1, px, py)) * P
        cz = (py + 0.1 + 0.8 * u01(self.seed, 2, px, py)) * P
        x, z = cx.copy(), cz.copy()
        for _ in range(6):
            wx, wz = self._warp(x, z)
            x = x - (wx - cx)
            z = z - (wz - cz)
        cont, _, _, vx, vy, _ = self._props(px, py)
        ids = u01(self.seed, 9, px, py)
        keep = (x >= x0 - m) & (x <= x1 + m) & (z >= z0 - m) & (z <= z1 + m)
        return [{"x": float(x[i]), "z": float(z[i]), "vx": float(vx[i]), "vz": float(vy[i]), "cont": bool(cont[i] > 0.5),
                 "id": float(ids[i])} for i in np.nonzero(keep)[0]]

    def plate_id(self, xk, zk) -> np.ndarray:
        """A number per plate (for previews)."""
        xk = np.asarray(xk, dtype=np.float64).ravel()
        zk = np.asarray(zk, dtype=np.float64).ravel()
        _, _, px, py, _, _, _, near = self._plates(xk, zk)
        return u01(self.seed, 9, np.take_along_axis(px, near[None], 0)[0], np.take_along_axis(py, near[None], 0)[0])
