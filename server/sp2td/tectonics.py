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


class Tectonics:
    def __init__(self, seed: int, settings: WorldSettings):
        self.seed = int(seed) & 0x7FFFFFFF
        self.s = settings
        self.P = float(settings.plate_size_km)
        self.activity = float(settings.tectonic_activity)
        bias = float(settings.water_bias)  # +1 = more water
        # Share of continental plates and where the coast sits in the continentality field.
        self.p_cont = float(np.clip(0.45 - 0.28 * bias, 0.08, 0.88))
        self.coast = 0.5 + 0.1 * bias
        self.border_w = float(np.clip(0.07 * self.P, 30.0, 160.0))  # km: width of the belts along plate borders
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
        cont = (u01(self.seed, 3, px, py) < self.p_cont).astype(np.float64)
        land = 250.0 + 600.0 * u01(self.seed, 4, px, py)
        ocean = -(3200.0 + 1300.0 * u01(self.seed, 5, px, py))
        ang = 2.0 * np.pi * u01(self.seed, 6, px, py)
        speed = 0.25 + 0.75 * u01(self.seed, 7, px, py)
        rank = u01(self.seed, 8, px, py)  # which plate rides over the other where two oceanic plates meet
        return cont, land, ocean, speed * np.cos(ang), speed * np.sin(ang), rank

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
        P, W = self.P, self.border_w

        u, v, px, py, sx, sy, extra, near = self._plates(xk, zk)
        cont_k, land_k, ocean_k, vx_k, vy_k, rank_k = self._props(px, py)  # (9, N) each
        nearest = lambda a: np.take_along_axis(a, near[None], axis=0)  # (1, N)

        # Plate interiors: weights over all nine nearby plates by how much farther their centre is than the nearest
        # one's (continuous everywhere, also where three plates meet).
        wk = np.exp(-(extra * P / (2.0 * W)) ** 2)
        wk /= wk.sum(axis=0, keepdims=True)
        cont = (wk * cont_k).sum(axis=0)
        # Coasts are not plate borders: continents spill over onto oceanic plates and break up into islands.
        cont = (cont + 0.75 * fbm(xk / (0.3 * P), zk / (0.3 * P), self.seed, 21, 6, gain=0.55)
                + 0.9 * self.ring_bonus(xk, zk))
        landness = smoothstep(self.coast - 0.12, self.coast + 0.12, cont)
        land_base = (wk * land_k).sum(axis=0)
        ocean_base = (wk * ocean_k).sum(axis=0)
        elev = ocean_base + (land_base - ocean_base) * landness
        elev += landness * (400.0 * fbm(xk / 90.0, zk / 90.0, self.seed, 22, 5))
        elev += (1.0 - landness) * (300.0 * fbm(xk / 120.0, zk / 120.0, self.seed, 23, 4))

        # Borders: every border between the nearest plate (1) and a neighbour (k) adds its belt, by the relative
        # motion across it. Summing all of them (instead of taking only the second-nearest plate) keeps the field
        # continuous where the second-nearest plate changes.
        s1x, s1y = nearest(sx), nearest(sy)
        c1, v1x, v1y, r1 = nearest(cont_k), nearest(vx_k), nearest(vy_k), nearest(rank_k)
        nx = sx - s1x
        ny = sy - s1y
        nl = np.hypot(nx, ny)
        self_k = nl < 1e-9
        nl = np.maximum(nl, 1e-9)
        nx = nx / nl
        ny = ny / nl
        d = np.maximum(((0.5 * (s1x + sx) - u[None]) * nx + (0.5 * (s1y + sy) - v[None]) * ny) * P, 0.0)  # km
        rx = v1x - vx_k
        ry = v1y - vy_k
        conv = np.clip((rx * nx + ry * ny) / 1.5, -1.0, 1.0)  # > 0: the plates close in
        shear = np.clip(np.abs(rx * ny - ry * nx) / 1.5, 0.0, 1.0)
        g = np.exp(-(d / W) ** 2)
        off = 1.0 - np.exp(-(d / (0.35 * W)) ** 2)  # 0 at the border: one-sided features stay continuous
        c2 = cont_k
        cc = c1 * c2
        co = c1 * (1.0 - c2)
        oc = (1.0 - c1) * c2
        oo = (1.0 - c1) * (1.0 - c2)
        closing = np.maximum(conv, 0.0)
        opening = np.maximum(-conv, 0.0)
        over = (r1 > rank_k).astype(np.float64)
        e = cc * closing * 3800.0 * g  # continental collision: high ranges on both sides
        e += co * closing * 2800.0 * np.exp(-((d - 1.2 * W) / W) ** 2) * off  # subduction: coastal range inland
        e += oc * closing * -2500.0 * np.exp(-((d - 0.5 * W) / (0.5 * W)) ** 2) * off  # ... and its trench
        e += oo * closing * (over * 4300.0 * np.exp(-((d - 0.6 * W) / (0.6 * W)) ** 2)
                             - (1.0 - over) * 1500.0 * np.exp(-((d - 0.4 * W) / (0.4 * W)) ** 2)) * off  # island arc
        e += oo * opening * 1700.0 * g  # mid-ocean ridge
        e += cc * opening * (-1400.0 * g + 600.0 * np.exp(-((d - 1.5 * W) / W) ** 2))  # rift valley and shoulders
        fault = fbm(xk / (0.3 * W), zk / (0.3 * W), self.seed, 25, 3) * 2.0
        e += shear * 700.0 * g * fault[None]  # transform faults
        e = np.where(self_k, 0.0, e).sum(axis=0)
        vary = 0.65 + 0.35 * fbm(xk / (1.5 * W), zk / (1.5 * W), self.seed, 24, 3)
        elev += self.activity * e * vary
        return elev.reshape(shape)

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
        cont_k, _, _, vx_k, vy_k, _ = self._props(px, py)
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
        out = {
            "id": u01(self.seed, 9, nearest(px)[0], nearest(py)[0]),
            "cont": nearest(cont_k)[0],
            "border_km": pick(d),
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
