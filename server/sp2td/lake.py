"""Water kept around the reserved zones: the giant lake around the vanilla islands and the sea around add-on islands.

The shore is a level set of the distance to each zone's rectangle: seen through a domain warp, pushed out or in by
noise, and pulled in where the tectonic map is high and out where it is low, so its shape follows the relief instead
of being a rounded rectangle. A zone of size L keeps water out to about L km from its rectangle (between 0.5 L and
~2 L depending on the place), never less than `guaranteed_km`: no land there in any block.

shore(x, z) is a signed distance in metres: < 0 water, > 0 land. It is used three times, always at the same points:
the conditioning map and the coarse map get pulled toward water (so the model draws a real lake bed and shores), and
every block and low grid is finally capped under the water line (a smooth minimum, so it stays continuous).
"""
from __future__ import annotations

import numpy as np

from .fastnoise import fbm
from .noise import smoothstep
from .settings import WorldSettings, Zone

STEP = 8  # native px between the shore samples of a block (they are interpolated in between)


def guaranteed_km(zone: Zone) -> float:
    """Water width that no warp can take away."""
    return max(0.5 * zone.size_km, 1.0)


class LakeField:
    def __init__(self, seed: int, settings: WorldSettings, tectonics=None):
        self.seed = int(seed) & 0x7FFFFFFF
        self.s = settings
        self.zones = list(settings.zones)
        self.tect = tectonics
        self.spacing = settings.spacing

    @property
    def empty(self) -> bool:
        return not self.zones

    def reach_m(self, zone: Zone) -> float:
        """Farthest the water of a zone can go from its rectangle, plus the coastal belt."""
        # reach <= 1.75 L (noise in [-1, 1]) plus a warp of at most 0.3 L * sqrt(2)
        return 1000.0 * (2.2 * zone.size_km + self.feather_km(zone))

    @staticmethod
    def feather_km(zone: Zone) -> float:
        """Width of the coastal belt over which land is allowed to rise from the water line."""
        return float(np.clip(0.3 * zone.size_km, 1.0, 8.0))

    def touches(self, x0: float, x1: float, z0: float, z1: float) -> bool:
        """The rectangle (game metres) can hold water or coastal belt of some zone."""
        for z in self.zones:
            r = self.reach_m(z)
            if x0 < z.max_x + r and x1 > z.min_x - r and z0 < z.max_z + r and z1 > z.min_z - r:
                return True
        return False

    def shore(self, X, Z) -> np.ndarray:
        """Signed distance to the shore (m), < 0 in water, at game coordinates X, Z (arrays)."""
        X = np.asarray(X, dtype=np.float64)
        Z = np.asarray(Z, dtype=np.float64)
        best = np.full(np.broadcast(X, Z).shape, np.inf)
        if not self.zones:
            return best
        xk = X / 1000.0
        zk = Z / 1000.0
        relief = None
        if self.tect is not None:
            relief = np.clip(self.tect.elevation(xk, zk) / 1500.0, -1.0, 1.0)
        for n, zone in enumerate(self.zones):
            L = zone.size_km
            f = float(np.clip(0.8 * L, 3.0, 80.0))  # feature size of the shore's bays and capes (km)
            salt = 40 + 7 * n
            wx = xk + 0.3 * L * fbm(xk / f, zk / f, self.seed, salt, 4)
            wz = zk + 0.3 * L * fbm(xk / f + 19.3, zk / f - 7.1, self.seed, salt + 1, 4)
            big = max(f, 0.35 * zone_span_km(zone))  # whole-lake lobes, at the scale of the reserved area
            reach = L * (1.0 + 0.25 * fbm(xk / (0.6 * f), zk / (0.6 * f), self.seed, salt + 2, 4)
                         + 0.2 * fbm(xk / big, zk / big, self.seed, salt + 3, 2))
            if relief is not None:
                reach = reach - 0.3 * L * relief
            s = _rect_distance(wx, wz, zone) - np.maximum(reach, guaranteed_km(zone))
            s = np.minimum(s, _rect_distance(xk, zk, zone) - guaranteed_km(zone))  # the guarantee, unwarped
            best = np.minimum(best, s * 1000.0)
        return best

    def feather_m(self, X, Z) -> np.ndarray:
        """Coastal belt width (m) of the nearest zone, per point."""
        X = np.asarray(X, dtype=np.float64)
        Z = np.asarray(Z, dtype=np.float64)
        best_d = np.full(np.broadcast(X, Z).shape, np.inf)
        out = np.full(best_d.shape, 3000.0)
        for zone in self.zones:
            d = _rect_distance(X / 1000.0, Z / 1000.0, zone) - zone.size_km
            nearer = d < best_d
            best_d = np.where(nearer, d, best_d)
            out = np.where(nearer, 1000.0 * self.feather_km(zone), out)
        return out

    # --- caps ---------------------------------------------------------------------------------------------------

    @staticmethod
    def cap(s: np.ndarray, feather: np.ndarray) -> np.ndarray:
        """Highest the ground may be at signed shore distance s (m): under water a bed that deepens from the shore,
        over the coastal belt a rise from 0 m that lets the model's own relief take over."""
        inside = np.maximum(-s, 0.0) / 1000.0  # km
        under = -(2.0 + np.minimum(400.0, 30.0 * np.sqrt(inside) + 20.0 * inside))
        t = np.clip(s / np.maximum(feather, 1.0), 0.0, None)
        over = 2500.0 * t ** 3 + 0.02 * np.maximum(s, 0.0)
        return np.where(s < 0.0, under, over)

    @staticmethod
    def soft_min(a: np.ndarray, b: np.ndarray, k: float = 6.0) -> np.ndarray:
        """Smooth minimum, never above min(a, b)."""
        m = np.minimum(a, b)
        return m - k * np.log1p(np.exp(-np.abs(a - b) / k))

    def apply_grid(self, elev: np.ndarray, i0: int, j0: int, step: int) -> np.ndarray:
        """Caps a grid of samples every `step` native px starting at native pixel (i0, j0)."""
        n, m = elev.shape
        X = (j0 + step * np.arange(m, dtype=np.float64))[None, :] * self.spacing
        Z = -(i0 + step * np.arange(n, dtype=np.float64))[:, None] * self.spacing
        if not self.touches(float(X.min()), float(X.max()), float(Z.min()), float(Z.max())):
            return elev
        X, Z = np.broadcast_arrays(X, Z)
        s = self.shore(X, Z)
        return self._cap(elev, s, self.feather_m(X, Z))

    def apply_block(self, elev: np.ndarray, i0: int, j0: int) -> np.ndarray:
        """Caps a block of native samples whose first pixel is (i0, j0). The shore is computed every STEP px on the
        global lattice (block origins are multiples of STEP) and interpolated, so shared edges match."""
        n, m = elev.shape
        x0, x1 = j0 * self.spacing, (j0 + m - 1) * self.spacing
        z1, z0 = -i0 * self.spacing, -(i0 + n - 1) * self.spacing
        if not self.touches(x0, x1, z0, z1):
            return elev
        if i0 % STEP or j0 % STEP:
            return self.apply_grid(elev, i0, j0, 1)
        gn = (n - 1 + STEP - 1) // STEP + 1
        gm = (m - 1 + STEP - 1) // STEP + 1
        GX = (j0 + STEP * np.arange(gm, dtype=np.float64))[None, :] * self.spacing
        GZ = -(i0 + STEP * np.arange(gn, dtype=np.float64))[:, None] * self.spacing
        GX, GZ = np.broadcast_arrays(GX, GZ)
        s = _upsample(self.shore(GX, GZ), n, m)
        f = _upsample(self.feather_m(GX, GZ), n, m)
        return self._cap(elev, s, f)

    def _cap(self, elev, s, feather):
        cap = self.cap(s, feather)
        out = self.soft_min(elev.astype(np.float64), cap)
        return np.where(s > 3.0 * feather, elev, out).astype(np.float32)

    # --- coarse ------------------------------------------------------------------------------------------------

    def water_fraction(self, ci0: int, ci1: int, cj0: int, cj1: int, cell_px: int) -> np.ndarray:
        """Share of each coarse cell under the lakes (4 x 4 samples per cell), and how deep inside (m) it is."""
        h, w = ci1 - ci0, cj1 - cj0
        if not self.zones:
            return np.zeros((h, w)), np.zeros((h, w))
        cs = cell_px * self.spacing
        if not self.touches(cj0 * cs, cj1 * cs, -ci1 * cs, -ci0 * cs):
            return np.zeros((h, w)), np.zeros((h, w))
        ci = (ci0 + np.arange(h))[:, None] * np.ones((1, w), dtype=np.int64)
        cj = (cj0 + np.arange(w))[None, :] * np.ones((h, 1), dtype=np.int64)
        return self.water_fraction_cells(ci, cj, cell_px)

    def water_fraction_cells(self, ci: np.ndarray, cj: np.ndarray, cell_px: int):
        """water_fraction for any set of coarse cells (integer index arrays of one shape)."""
        ci = np.asarray(ci, dtype=np.int64)
        cj = np.asarray(cj, dtype=np.int64)
        frac = np.zeros(ci.shape)
        inside = np.zeros(ci.shape)
        if not self.zones:
            return frac, inside
        cs = cell_px * self.spacing
        # Only the cells some lake can reach (the shore costs ~20 us a point).
        cx = (cj + 0.5) * cs
        cz = -(ci + 0.5) * cs
        near = np.zeros(ci.shape, dtype=bool)
        for z in self.zones:
            d = 1000.0 * _rect_distance(cx / 1000.0, cz / 1000.0, z)
            near |= d < self.reach_m(z) + 0.75 * cs
        if not near.any():
            return frac, inside
        sub = (np.arange(4) + 0.5) / 4.0
        Z = -(ci[near][:, None, None] + sub[None, :, None]) * cs
        X = (cj[near][:, None, None] + sub[None, None, :]) * cs
        X, Z = np.broadcast_arrays(X, Z)
        s = self.shore(X, Z)
        frac[near] = (s < 0).mean(axis=(1, 2))
        inside[near] = np.maximum(-s, 0.0).mean(axis=(1, 2))
        return frac, inside


def zone_span_km(zone: Zone) -> float:
    return max(zone.max_x - zone.min_x, zone.max_z - zone.min_z) / 1000.0


def _rect_distance(xk, zk, zone: Zone) -> np.ndarray:
    """Distance (km) from points (km) to the zone's rectangle, 0 inside."""
    dx = np.maximum(0.0, np.maximum(zone.min_x / 1000.0 - xk, xk - zone.max_x / 1000.0))
    dz = np.maximum(0.0, np.maximum(zone.min_z / 1000.0 - zk, zk - zone.max_z / 1000.0))
    return np.sqrt(dx * dx + dz * dz)


def _upsample(g: np.ndarray, n: int, m: int) -> np.ndarray:
    """Bilinear from a grid every STEP px to n x m px (pixel k sits at k / STEP on the grid)."""
    r = np.arange(n, dtype=np.float64) / STEP
    c = np.arange(m, dtype=np.float64) / STEP
    r0 = np.minimum(np.floor(r).astype(np.int64), g.shape[0] - 2)
    c0 = np.minimum(np.floor(c).astype(np.int64), g.shape[1] - 2)
    fr = (r - r0)[:, None]
    fc = (c - c0)[None, :]
    a = g[r0][:, c0]
    b = g[r0][:, c0 + 1]
    cc = g[r0 + 1][:, c0]
    d = g[r0 + 1][:, c0 + 1]
    return (a * (1 - fr) * (1 - fc) + b * (1 - fr) * fc + cc * fr * (1 - fc) + d * fr * fc)
